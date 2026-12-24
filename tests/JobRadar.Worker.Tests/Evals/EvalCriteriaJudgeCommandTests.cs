using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests.Evals;

/// <summary>
/// The worker's <c>eval criteria-judge</c> command (#247) over a synthetic temp dataset, a scripted source-filter chat
/// client and a fake criteria judge: counts, the drop-threshold sweep, the gates, refusals and the content-free report.
/// No database. It writes to the process-wide console, so the class runs in the non-parallel console collection.
/// </summary>
[Collection(ConsoleCaptureGroup.Name)]
public sealed class EvalCriteriaJudgeCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-eval-criteria-judge-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- AC1: the hand-computed report ---------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheReportHoldsTheHandComputedCountsRatesAndSweepAtTheConfiguredThreshold()
    {
        var (dataset, parser, judge) = FourCaseScenario();

        var run = await RunAsync(dataset, parser, judge, Config(minAccuracy: 0.8), dropProbability: "0.8");

        // 6 expected criteria, 5 correct (case C's location is judged fails); 5 judged, 1 unclear.
        // Case C's fails at 0.65 is a false drop at 0.5 and 0.6 only.
        Assert.Equal(
            [
                "cases=4", "criteria=6", "correct=5", "accuracy=0.8333", "min_accuracy=0.8", "judged=5", "unclear_rate=0.2",
                "drop_probability=0.8", "false_drops=0",
                "false_drops_at_0.5=1", "false_drops_at_0.6=1", "false_drops_at_0.7=0", "false_drops_at_0.8=0", "false_drops_at_0.9=0",
                "unmatched_expected=0", "extra_criteria=0", "parse_failures=0", "judge_failures=0", "status=passed",
            ],
            run.Lines);
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(4, parser.Calls.Count);
    }

    // ---- AC2: a clean run passes --------------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EveryCriterionMatchingItsExpectedVerdictExitsZeroWithStatusPassed()
    {
        var dataset = NewDataset(
            Case("case-a", "filter-a", "payload-a", Expect("Contract", "meets")),
            Case("case-b", "filter-b", "payload-b", Expect("Skill", "fails")));
        var parser = Parser(("filter-a", [Criterion("Contract")]), ("filter-b", [Criterion("Skill")]));
        var judge = new FakeJudge().On("payload-a", (CriterionAnswer.Meets, 0.02)).On("payload-b", (CriterionAnswer.Fails, 0.95));

        var run = await RunAsync(dataset, parser, judge);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("accuracy=1", run.Lines);
        Assert.Contains("false_drops=0", run.Lines);
        Assert.Equal("status=passed", run.Lines[^1]);
    }

    // ---- #305 AC11: the eval host has no database, so the parser asks for Polish descriptions -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheParserRequestOfACaseAsksForPolishDescriptionsAndTheReportIsUnchanged()
    {
        var dataset = NewDataset(Case("case-a", "filter-a", "payload-a", Expect("Contract", "meets")));
        var parser = Parser(("filter-a", [Criterion("Contract")]));
        var judge = new FakeJudge().On("payload-a", (CriterionAnswer.Meets, 0.02));

        var run = await RunAsync(dataset, parser, judge);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("accuracy=1", run.Lines);
        Assert.Equal("status=passed", run.Lines[^1]);
        var user = Assert.Single(Assert.Single(parser.Calls).Messages, m => m.Role == ChatRole.User).Text;
        Assert.Equal("Polish", JsonNode.Parse(user)!["language"]!.GetValue<string>());
    }

    // ---- #366: JustJoinIt and NoFluffJobs are legacy boards without search fields ----------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(OfferSource.JustJoinItKind)]
    [InlineData(OfferSource.NoFluffJobsKind)]
    public async Task ALegacyBoardLineIsAcceptedAndItsFilterIsParsedWithNoBoardFieldsOffered(string board)
    {
        var dataset = NewDataset(CaseWith("case-a", "filter-a", "payload-a", [Expect("Contract", "meets")], board: board));
        var parser = Parser(("filter-a", [Criterion("Contract")]));
        var judge = new FakeJudge().On("payload-a", (CriterionAnswer.Meets, 0.02));

        var run = await RunAsync(dataset, parser, judge);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("status=passed", run.Lines[^1]);
        var user = Assert.Single(Assert.Single(parser.Calls).Messages, m => m.Role == ChatRole.User).Text;
        Assert.Empty(JsonNode.Parse(user)!["board_fields"]!.AsArray());
    }

    // ---- #306: each case's language is the owner's language the parser is asked for --------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EachCaseAsksTheParserForItsOwnLanguageAndAMissingFieldMeansPolish()
    {
        var dataset = NewDataset(
            CaseWith("pl-filter", "umowa B2B filter-pl", "English offer payload-pl", [Expect("Contract", "meets")], language: "pl"),
            CaseWith("en-filter", "B2B contract filter-en", "polska oferta payload-en", [Expect("Contract", "meets")], language: "en"),
            Case("no-field", "filter-none", "payload-none", Expect("Contract", "meets")));
        var parser = Parser(("filter-pl", [Criterion("Contract")]), ("filter-en", [Criterion("Contract")]), ("filter-none", [Criterion("Contract")]));
        var judge = new FakeJudge()
            .On("payload-pl", (CriterionAnswer.Meets, 0.02))
            .On("payload-en", (CriterionAnswer.Meets, 0.02))
            .On("payload-none", (CriterionAnswer.Meets, 0.02));

        var run = await RunAsync(dataset, parser, judge);

        Assert.Equal(0, run.ExitCode);
        Assert.DoesNotContain(run.Lines, l => l.StartsWith("refused=", StringComparison.Ordinal));
        Assert.Contains("cases=3", run.Lines);
        Assert.Contains("correct=3", run.Lines);
        Assert.Equal("status=passed", run.Lines[^1]);
        Assert.Equal("Polish", RequestedLanguage(parser, "filter-pl"));
        Assert.Equal("English", RequestedLanguage(parser, "filter-en"));
        Assert.Equal("Polish", RequestedLanguage(parser, "filter-none"));
    }

    private static string RequestedLanguage(ScriptedChatClient parser, string marker)
    {
        var user = Assert.Single(Assert.Single(parser.CallsFor(marker)).Messages, m => m.Role == ChatRole.User).Text;
        return JsonNode.Parse(user)!["language"]!.GetValue<string>();
    }

    // ---- AC3: a false drop fails the run whatever the accuracy ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailsAnswerAtOrAboveTheThresholdWhereMeetsWasExpectedIsAFalseDropAndExitsOne()
    {
        var dataset = NewDataset(
            Case("case-a", "filter-a", "payload-a", Expect("Contract", "meets"), Expect("WorkMode", "meets")),
            Case("case-b", "filter-b", "payload-b", Expect("Skill", "fails")));
        var parser = Parser(("filter-a", [Criterion("Contract"), Criterion("WorkMode")]), ("filter-b", [Criterion("Skill")]));
        var judge = new FakeJudge()
            .On("payload-a", (CriterionAnswer.Meets, 0.01), (CriterionAnswer.Fails, 0.85))
            .On("payload-b", (CriterionAnswer.Fails, 0.9));

        var run = await RunAsync(dataset, parser, judge, Config(minAccuracy: 0.5), dropProbability: "0.8");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("accuracy=0.6667", run.Lines);
        Assert.Contains("false_drops=1", run.Lines);
        Assert.Equal("status=below_threshold", run.Lines[^1]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailsAnswerBelowTheThresholdIsNoFalseDropThereButCountsAtEveryLowerSweepThreshold()
    {
        var dataset = NewDataset(Case("case-a", "filter-a", "payload-a", Expect("Location", "unclear")));
        var parser = Parser(("filter-a", [Criterion("Location")]));
        var judge = new FakeJudge().On("payload-a", (CriterionAnswer.Fails, 0.75));

        var run = await RunAsync(dataset, parser, judge, Config(minAccuracy: 0), dropProbability: "0.8");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("false_drops=0", run.Lines);
        Assert.Contains("false_drops_at_0.5=1", run.Lines);
        Assert.Contains("false_drops_at_0.6=1", run.Lines);
        Assert.Contains("false_drops_at_0.7=1", run.Lines);
        Assert.Contains("false_drops_at_0.8=0", run.Lines);
        Assert.Contains("false_drops_at_0.9=0", run.Lines);
    }

    // ---- AC4: accuracy below the gate fails the run -------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NoFalseDropButAccuracyBelowTheGateExitsOneWithStatusBelowThreshold()
    {
        var dataset = NewDataset(Case("case-a", "filter-a", "payload-a", Expect("Contract", "fails"), Expect("Skill", "meets")));
        var parser = Parser(("filter-a", [Criterion("Contract"), Criterion("Skill")]));
        var judge = new FakeJudge().On("payload-a", (CriterionAnswer.Meets, 0.1), (CriterionAnswer.Meets, 0.1));

        var run = await RunAsync(dataset, parser, judge);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("accuracy=0.5", run.Lines);
        Assert.Contains("false_drops=0", run.Lines);
        Assert.Equal("status=below_threshold", run.Lines[^1]);
    }

    // ---- AC5: an invalid dataset refuses before any model call ---------------------------------------------------------

    public static TheoryData<string> InvalidLines() =>
    [
        "{not json",
        Case("x", "f", "p", Expect("Skill", "meets")).Without("id"),
        Case("x", "f", "p", Expect("Skill", "meets")).Without("board"),
        Case("x", "f", "p", Expect("Skill", "meets")).Without("filter"),
        Case("x", "f", "p", Expect("Skill", "meets")).Without("payload"),
        Case("x", "f", "p", Expect("Skill", "meets")).Without("expected"),
        Case("x", "f", "p").ToJsonString(),
        CaseWith("x", "f", "p", [Expect("Skill", "meets")], board: "Rss").ToJsonString(),
        Case("x", "f", "p", Expect("Hobby", "meets")).ToJsonString(),
        Case("x", "f", "p", Expect("Skill", "maybe")).ToJsonString(),
        Case("x", "f", "p", Expect("SalaryFloor", "fails")).ToJsonString(),
        CaseWith("x", "f", "p", [Expect("Skill", "meets")], language: "de").ToJsonString(),
        CaseWith("x", "f", "p", [Expect("Skill", "meets")], language: "").ToJsonString(),
        WithLanguage(Case("x", "f", "p", Expect("Skill", "meets")), null),
        WithLanguage(Case("x", "f", "p", Expect("Skill", "meets")), 1),
        WithLanguage(Case("x", "f", "p", Expect("Skill", "meets")), new JsonArray("pl")),
    ];

    private static string WithLanguage(JsonObject node, JsonNode? language)
    {
        node["language"] = language;
        return node.ToJsonString();
    }

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(InvalidLines))]
    public async Task AnInvalidLineRefusesTheRunWithExitTwoBeforeAnyModelCall(string line)
    {
        var dataset = RawDataset(Case("good", "filter-a", "payload-a", Expect("Skill", "meets")).ToJsonString(), line);
        var parser = Parser(("filter-a", [Criterion("Skill")]));
        var judge = new FakeJudge().On("payload-a", (CriterionAnswer.Meets, 0.1));

        var run = await RunAsync(dataset, parser, judge);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=dataset_invalid"], run.Lines);
        Assert.Empty(parser.Calls);
        Assert.Empty(judge.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARepeatedIdRefusesTheRunWithExitTwoBeforeAnyModelCall()
    {
        var dataset = NewDataset(
            Case("same", "filter-a", "payload-a", Expect("Skill", "meets")),
            Case("same", "filter-a", "payload-a", Expect("Skill", "meets")));
        var parser = Parser(("filter-a", [Criterion("Skill")]));
        var judge = new FakeJudge().On("payload-a", (CriterionAnswer.Meets, 0.1));

        var run = await RunAsync(dataset, parser, judge);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=dataset_invalid"], run.Lines);
        Assert.Empty(parser.Calls);
        Assert.Empty(judge.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMissingDirectoryIsRefusedAsDatasetMissing()
    {
        var parser = Parser();
        var judge = new FakeJudge();

        var run = await RunAsync(Path.Combine(_root, "absent"), parser, judge);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=dataset_missing"], run.Lines);
        Assert.Empty(parser.Calls);
        Assert.Empty(judge.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnEmptyDirectoryIsRefusedAsDatasetEmpty()
    {
        var parser = Parser();
        var judge = new FakeJudge();

        var run = await RunAsync(Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName, parser, judge);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=dataset_empty"], run.Lines);
        Assert.Empty(parser.Calls);
        Assert.Empty(judge.Calls);
    }

    // ---- AC6: the salary floor is compared in code --------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASalaryFloorIsCheckedInCodeNeverSentToTheJudgeAndNeverDrops()
    {
        var below = new JsonArray(Range(150, 170, "PLN", "hour"));
        var noComparable = new JsonArray(Range(5000, 8000, "EUR", "month"));
        var dataset = NewDataset(
            CaseWith("below", "filter-below", "payload-below", [Expect("SalaryFloor", "fails"), Expect("Contract", "meets")], below),
            CaseWith("none", "filter-none", "payload-none", [Expect("SalaryFloor", "unclear")], noComparable));
        var parser = Parser(
            ("filter-below", [Floor(180, "PLN", "Hour"), Criterion("Contract")]),
            ("filter-none", [Floor(180, "PLN", "Hour")]));
        var judge = new FakeJudge().On("payload-below", (CriterionAnswer.Meets, 0.0));

        var run = await RunAsync(dataset, parser, judge, Config(minAccuracy: 1));

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("criteria=3", run.Lines);
        Assert.Contains("correct=3", run.Lines);
        Assert.Contains("judged=1", run.Lines);
        Assert.Contains("false_drops=0", run.Lines);
        Assert.Contains("false_drops_at_0.5=0", run.Lines);
        Assert.Contains("false_drops_at_0.9=0", run.Lines);
        var call = Assert.Single(judge.Calls);
        Assert.DoesNotContain(call.Criteria.Criteria, c => c.Kind == SourceCriterionKind.SalaryFloor);
    }

    // ---- AC7: parser and judge failures count as incorrect, drop nothing, and the run goes on --------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AParserOrJudgeFailureCountsTheCaseIncorrectDropsNothingAndTheRunGoesOn()
    {
        var dataset = NewDataset(
            Case("parse-fails", "filter-parse", "payload-parse", Expect("Contract", "meets"), Expect("Skill", "meets")),
            Case("judge-fails", "filter-judge", "payload-judge", Expect("Location", "meets")),
            Case("fine", "filter-fine", "payload-fine", Expect("Skill", "fails")));
        var parser = Parser(("filter-judge", [Criterion("Location")]), ("filter-fine", [Criterion("Skill")]))
            .On("filter-parse", ScriptedAnswer.Throw(new LlmRequestFailedException(500, "status")));
        var judge = new FakeJudge()
            .Failing("payload-judge", CriteriaJudgeFailure.Unreachable)
            .On("payload-fine", (CriterionAnswer.Fails, 0.99));

        var run = await RunAsync(dataset, parser, judge, Config(minAccuracy: 0));

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("criteria=4", run.Lines);
        Assert.Contains("correct=1", run.Lines);
        Assert.Contains("parse_failures=1", run.Lines);
        Assert.Contains("parse_failure_request_failed=1", run.Lines);
        Assert.Contains("judge_failures=1", run.Lines);
        Assert.Contains("judge_failure_unreachable=1", run.Lines);
        Assert.Contains("false_drops=0", run.Lines);
        Assert.Equal(2, judge.Calls.Length);
    }

    // ---- AC8: no content on any sink ----------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NoCaseIdFilterPayloadDescriptionOrModelOutputReachesStdoutStderrOrLogsOnPassFailAndRefusalRuns()
    {
        var canary = TelemetryCanary.Create();
        var c = canary.Value;
        var lines = new[]
        {
            Case("id-" + c, "filter-a " + c, "payload-a " + c, Expect("Contract", "meets")).ToJsonString(),
            Case("id2-" + c, "filter-b " + c, "payload-b " + c, Expect("Skill", "meets")).ToJsonString(),
        };
        var dataset = RawDataset(lines);
        var refused = RawDataset([.. lines, "{\"id\":\"" + c + "\"}"]);
        ScriptedChatClient NewParser() => Parser(("filter-a", [Criterion("Contract", c)]), ("filter-b", [Criterion("Skill", c)]));

        var passParser = NewParser();
        var pass = await RunAsync(dataset, passParser, new FakeJudge().On("payload-a", (CriterionAnswer.Meets, 0.0)).On("payload-b", (CriterionAnswer.Meets, 0.0)));
        var fail = await RunAsync(dataset, NewParser(), new FakeJudge().On("payload-a", (CriterionAnswer.Fails, 0.99)).On("payload-b", (CriterionAnswer.Meets, 0.0)));
        var refusal = await RunAsync(refused, NewParser(), new FakeJudge());

        Assert.Equal(0, pass.ExitCode);
        Assert.Equal(1, fail.ExitCode);
        Assert.Equal(2, refusal.ExitCode);
        Assert.All(passParser.Calls, call => Assert.Contains(call.Messages, m => m.Text.Contains(c, StringComparison.Ordinal)));
        foreach (var run in new[] { pass, fail, refusal })
        {
            Assert.DoesNotContain(c, run.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain(c, run.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain("filter-", run.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("payload-", run.StandardOutput, StringComparison.Ordinal);
            Assert.All(run.Logs, entry => Assert.All(entry.AllText(), text => Assert.DoesNotContain(c, text, StringComparison.Ordinal)));
        }
    }

    // ---- AC9: the configured Criteria:DropProbability is the production rule's threshold -------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANonDefaultDropProbabilityInTheHostConfigurationChangesTheReportedThresholdAndFalseDrops()
    {
        var (dataset, parser, judge) = FourCaseScenario();
        var (dataset2, parser2, judge2) = FourCaseScenario();

        var atDefault = await RunAsync(dataset, parser, judge, Config(minAccuracy: 0.8));
        var atSixty = await RunAsync(dataset2, parser2, judge2, Config(minAccuracy: 0.8), dropProbability: "0.6");

        Assert.Contains($"drop_probability={new CriteriaOptions().DropProbability}", atDefault.Lines);
        Assert.Contains("false_drops=0", atDefault.Lines);
        Assert.Equal(0, atDefault.ExitCode);
        Assert.Contains("drop_probability=0.6", atSixty.Lines);
        Assert.Contains("false_drops=1", atSixty.Lines);
        Assert.Equal(1, atSixty.ExitCode);
    }

    // ---- AC11: an out-of-range gate refuses -----------------------------------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(1.5)]
    [InlineData(-0.1)]
    public async Task AMinAccuracyOutsideZeroToOneRefusesWithConfigInvalid(double minAccuracy)
    {
        var dataset = NewDataset(Case("case-a", "filter-a", "payload-a", Expect("Skill", "meets")));
        var parser = Parser(("filter-a", [Criterion("Skill")]));
        var judge = new FakeJudge().On("payload-a", (CriterionAnswer.Meets, 0.1));

        var run = await RunAsync(dataset, parser, judge, Config(minAccuracy: minAccuracy));

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=config_invalid"], run.Lines);
        Assert.Empty(parser.Calls);
        Assert.Empty(judge.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASweepValueOutsideZeroToOneRefusesWithConfigInvalid()
    {
        var dataset = NewDataset(Case("case-a", "filter-a", "payload-a", Expect("Skill", "meets")));
        var parser = Parser(("filter-a", [Criterion("Skill")]));
        var judge = new FakeJudge();

        var run = await RunAsync(dataset, parser, judge, Config(minAccuracy: 0.9, sweep: [0.5, 2]));

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=config_invalid"], run.Lines);
        Assert.Empty(parser.Calls);
    }

    // ---- arrangement ---------------------------------------------------------------------------------------------------

    private sealed record EvalRun(int ExitCode, string StandardOutput, string StandardError, IReadOnlyCollection<CapturedLogEntry> Logs)
    {
        public IReadOnlyList<string> Lines => StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
    }

    /// <summary>
    /// A: contract meets + work mode unclear, answered meets/unclear. B: skill expected fails, answered fails 0.9.
    /// C: location expected meets, answered fails 0.65. D: salary floor below the ranges (fails) + contract meets.
    /// </summary>
    private (string Dataset, ScriptedChatClient Parser, FakeJudge Judge) FourCaseScenario()
    {
        var dataset = NewDataset(
            Case("case-a", "filter-a", "payload-a", Expect("Contract", "meets"), Expect("WorkMode", "unclear")),
            Case("case-b", "filter-b", "payload-b", Expect("Skill", "fails")),
            Case("case-c", "filter-c", "payload-c", Expect("Location", "meets")),
            CaseWith("case-d", "filter-d", "payload-d", [Expect("SalaryFloor", "fails"), Expect("Contract", "meets")], new JsonArray(Range(150, 170, "PLN", "hour"))));
        var parser = Parser(
            ("filter-a", [Criterion("Contract"), Criterion("WorkMode")]),
            ("filter-b", [Criterion("Skill")]),
            ("filter-c", [Criterion("Location")]),
            ("filter-d", [Floor(180, "PLN", "Hour"), Criterion("Contract")]));
        var judge = new FakeJudge()
            .On("payload-a", (CriterionAnswer.Meets, 0.05), (CriterionAnswer.Unclear, 0.1))
            .On("payload-b", (CriterionAnswer.Fails, 0.9))
            .On("payload-c", (CriterionAnswer.Fails, 0.65))
            .On("payload-d", (CriterionAnswer.Meets, 0.0));
        return (dataset, parser, judge);
    }

    private static async Task<EvalRun> RunAsync(string dataset, ScriptedChatClient parser, FakeJudge judge, string? configPath = null, string? dropProbability = null)
    {
        using var console = new CapturedConsole();
        var logs = new CollectingLoggerProvider();
        var exitCode = await WorkerHost.RunAsync(["eval", "criteria-judge", "--dataset", dataset], builder =>
        {
            if (dropProbability is not null)
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [CriteriaOptions.DropProbabilitySetting] = dropProbability });
            }

            builder.Services.AddSingleton<ILoggerProvider>(logs);
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.SourceFilter, parser);
            builder.Services.AddSingleton<ICriteriaJudge>(judge);
        }, configPath);
        return new EvalRun(exitCode, console.StandardOutput, console.StandardError, logs.Entries);
    }

    private string Config(double minAccuracy, double[]? sweep = null)
    {
        var tracked = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Evals", "eval-config.json")))!.AsObject();
        tracked["criteriaJudge"] = new JsonObject
        {
            ["minAccuracy"] = minAccuracy,
            ["sweepDropProbabilities"] = new JsonArray((sweep ?? [0.5, 0.6, 0.7, 0.8, 0.9]).Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
        };
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + "-eval-config.json");
        File.WriteAllText(path, tracked.ToJsonString());
        return path;
    }

    private string NewDataset(params JsonObject[] cases) => RawDataset(cases.Select(c => c.ToJsonString()).ToArray());

    private string RawDataset(params string[] lines)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllLines(Path.Combine(directory, "cases.jsonl"), lines);
        return directory;
    }

    private static JsonObject Case(string id, string filter, string payload, params JsonObject[] expected) =>
        CaseWith(id, filter, payload, expected);

    private static JsonObject CaseWith(string id, string filter, string payload, JsonObject[] expected, JsonArray? ranges = null, string board = OfferSource.JustJoinItKind, string? language = null)
    {
        var node = new JsonObject
        {
            ["id"] = id,
            ["board"] = board,
            ["filter"] = filter,
            ["payload"] = $"Synthetic offer text {payload}. A made-up role for tests.",
            ["expected"] = new JsonArray(expected.Select(e => (JsonNode?)e.DeepClone()).ToArray()),
        };
        if (ranges is not null)
        {
            node["extraction"] = new JsonObject { ["salaryRanges"] = ranges };
        }

        if (language is not null)
        {
            node["language"] = language;
        }

        return node;
    }

    private static JsonObject Expect(string kind, string verdict) => new() { ["kind"] = kind, ["verdict"] = verdict };

    private static JsonObject Range(decimal min, decimal max, string currency, string period) => new()
    {
        ["contractType"] = "B2B",
        ["min"] = min,
        ["max"] = max,
        ["currency"] = currency,
        ["period"] = period,
    };

    private static JsonObject Criterion(string kind, string? extra = null) => new()
    {
        ["kind"] = kind,
        ["description"] = $"Synthetic {kind} wish {extra}".Trim(),
        ["salary"] = null,
        ["board_field"] = null,
    };

    private static JsonObject Floor(decimal amount, string currency, string period) => new()
    {
        ["kind"] = "SalaryFloor",
        ["description"] = "Synthetic salary floor",
        ["salary"] = new JsonObject { ["amount"] = amount, ["currency"] = currency, ["period"] = period },
        ["board_field"] = null,
    };

    /// <summary>A source-filter client answering each filter marker with the given criteria.</summary>
    private static ScriptedChatClient Parser(params (string Marker, JsonObject[] Criteria)[] scripts)
    {
        var client = new ScriptedChatClient();
        foreach (var (marker, criteria) in scripts)
        {
            var answer = new JsonObject
            {
                ["criteria"] = new JsonArray(criteria.Select(c => (JsonNode?)c.DeepClone()).ToArray()),
                ["unusable"] = new JsonArray(),
            };
            client.On(marker, ScriptedAnswer.Reply(answer.ToJsonString()));
        }

        return client;
    }

    internal sealed record JudgeCall(string OfferText, SourceCriteria Criteria);

    /// <summary>
    /// A fake <see cref="ICriteriaJudge"/>: an offer text containing a marker gets one answer (with its 'fails'
    /// probability) per criterion, in the order the criteria were sent, or a typed failure. Records every call.
    /// </summary>
    private sealed class FakeJudge : ICriteriaJudge
    {
        private readonly Dictionary<string, (CriterionAnswer Answer, double Fails)[]> _answers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CriteriaJudgeFailure> _failures = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<JudgeCall> _calls = new();

        public JudgeCall[] Calls => _calls.ToArray();

        public FakeJudge On(string marker, params (CriterionAnswer Answer, double Fails)[] answers)
        {
            _answers[marker] = answers;
            return this;
        }

        public FakeJudge Failing(string marker, CriteriaJudgeFailure failure)
        {
            _failures[marker] = failure;
            return this;
        }

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            _calls.Enqueue(new JudgeCall(offerText, criteria));
            var failure = _failures.FirstOrDefault(f => offerText.Contains(f.Key, StringComparison.Ordinal));
            if (failure.Key is not null)
            {
                return Task.FromResult(new CriteriaJudgment([], 0m, failure.Value));
            }

            var answers = _answers.First(a => offerText.Contains(a.Key, StringComparison.Ordinal)).Value;
            var verdicts = criteria.Criteria
                .Select((c, i) => new CriterionVerdict(
                    c.Id,
                    CriterionVerdictStatus.Answered,
                    answers[i].Answer,
                    new CriterionProbabilities(Math.Max(0, 1 - answers[i].Fails), answers[i].Fails, 0)))
                .ToList();
            return Task.FromResult(new CriteriaJudgment(verdicts, 0m, null));
        }
    }
}

/// <summary>Helpers for building invalid dataset lines.</summary>
internal static class JsonObjectLineExtensions
{
    public static string Without(this JsonObject node, string property)
    {
        var copy = node.DeepClone().AsObject();
        copy.Remove(property);
        return copy.ToJsonString();
    }
}
