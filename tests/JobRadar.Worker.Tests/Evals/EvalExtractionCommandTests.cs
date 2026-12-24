using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Worker.Evals;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests.Evals;

/// <summary>
/// The worker's <c>eval extraction</c> command (#119) over a synthetic temp dataset and a scripted extraction client:
/// metrics, thresholds, model pins and overrides, refusals and the content-free report. No database. It writes its
/// report to the process-wide console, so the class runs in the non-parallel console collection.
/// </summary>
[Collection(ConsoleCaptureGroup.Name)]
public sealed class EvalExtractionCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-eval-extraction-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- AC1: a passing run's metrics and report ----------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task APassingRunWritesTheHandComputedMetricsAndExitsZeroWithStatusPassed()
    {
        var dataset = NewDataset(Case("case-1"), Case("case-2"), Case("case-3"), Case("case-4"));
        var outFile = OutFile();
        var client = Client(
            ("case-1", ScriptedAnswer.Reply(Answer("case-1"), 0.001)),
            ("case-2", ScriptedAnswer.Reply(Answer("case-2"), 0.002)),
            ("case-3", ScriptedAnswer.Reply(Answer("case-3"), 0.003)),
            ("case-4", ScriptedAnswer.Reply(Answer("case-4"))));

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile], client);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(4, client.Calls.Count);
        using var metrics = Metrics(outFile);
        var root = metrics.RootElement;
        Assert.Equal(4, root.GetProperty("cases").GetInt32());
        Assert.Equal(100m, root.GetProperty("salaryExactPercent").GetDecimal());
        Assert.Equal(1d, root.GetProperty("requiredSkillsF1").GetDouble());
        Assert.Equal(0, root.GetProperty("failures").GetInt32());
        Assert.Equal(0.006m, root.GetProperty("costUsd").GetDecimal());
        Assert.Equal(1, root.GetProperty("callsWithoutReportedCost").GetInt32());
        Assert.Equal(EvalConfig.Load().Models.Extraction, root.GetProperty("model").GetString());
        Assert.Equal(95m, root.GetProperty("thresholds").GetProperty("salaryExactPercent").GetDecimal());
        Assert.Equal(0.9d, root.GetProperty("thresholds").GetProperty("requiredSkillsF1").GetDouble());
        Assert.True(root.GetProperty("passed").GetBoolean());
        Assert.Equal("status=passed", run.Lines[^1]);
    }

    // ---- AC1: numerically equal amounts at different decimal scales are exact ------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EqualSalaryAmountsWrittenAtDifferentDecimalScalesAreSalaryExact()
    {
        var dataset = NewDataset(Case("case-1"), Case("case-2"));
        var outFile = OutFile();
        // The expected ranges hold 100 and 150; the answers write the same amounts as 100.00/150.0 and 100.0/150.00.
        var scaledOne = new JsonArray(new JsonObject
        {
            ["contractType"] = "B2B",
            ["min"] = JsonValue.Create(100.00m),
            ["max"] = JsonValue.Create(150.0m),
            ["currency"] = "PLN",
            ["period"] = "hour",
        });
        var scaledTwo = new JsonArray(new JsonObject
        {
            ["contractType"] = "B2B",
            ["min"] = JsonValue.Create(100.0m),
            ["max"] = JsonValue.Create(150.00m),
            ["currency"] = "PLN",
            ["period"] = "hour",
        });
        var client = Client(
            ("case-1", ScriptedAnswer.Reply(Answer("case-1", salaryRanges: scaledOne))),
            ("case-2", ScriptedAnswer.Reply(Answer("case-2", salaryRanges: scaledTwo))));

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile], client);

        Assert.Equal(0, run.ExitCode);
        using var metrics = Metrics(outFile);
        Assert.Equal(100m, metrics.RootElement.GetProperty("salaryExactPercent").GetDecimal());
        Assert.True(metrics.RootElement.GetProperty("passed").GetBoolean());
    }

    // ---- #432 AC10: an answer key with a long contract name still scores exact -----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnExpectedRangeWrittenKontraktB2BIsSalaryExactWhetherTheAnswerWritesTheLongOrTheShortName()
    {
        static JsonArray Ranges(string contractType) => new(new JsonObject
        {
            ["contractType"] = contractType,
            ["min"] = 100,
            ["max"] = 150,
            ["currency"] = "PLN",
            ["period"] = "hour",
        });
        var dataset = NewDataset(
            Case("case-1", salaryRanges: Ranges("kontrakt B2B")),
            Case("case-2", salaryRanges: Ranges("kontrakt B2B")));
        var outFile = OutFile();
        var client = Client(
            ("case-1", ScriptedAnswer.Reply(Answer("case-1", salaryRanges: Ranges("kontrakt B2B")))),
            ("case-2", ScriptedAnswer.Reply(Answer("case-2", salaryRanges: Ranges("B2B")))));

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile], client);

        Assert.Equal(0, run.ExitCode);
        using var metrics = Metrics(outFile);
        Assert.Equal(100m, metrics.RootElement.GetProperty("salaryExactPercent").GetDecimal());
    }

    // ---- AC2: each threshold alone sets exit 1 ------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASalaryExactRateBelow95ExitsOneWithPassedFalseAndStatusBelowThreshold()
    {
        var dataset = NewDataset(Case("case-1"), Case("case-2"), Case("case-3"), Case("case-4"));
        var outFile = OutFile();
        var wrongSalary = new JsonArray(new JsonObject
        {
            ["contractType"] = "B2B",
            ["min"] = 999,
            ["max"] = 1500,
            ["currency"] = "PLN",
            ["period"] = "hour",
        });
        var client = Client(
            ("case-1", ScriptedAnswer.Reply(Answer("case-1"))),
            ("case-2", ScriptedAnswer.Reply(Answer("case-2"))),
            ("case-3", ScriptedAnswer.Reply(Answer("case-3"))),
            ("case-4", ScriptedAnswer.Reply(Answer("case-4", salaryRanges: wrongSalary))));

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile], client);

        Assert.Equal(1, run.ExitCode);
        using var metrics = Metrics(outFile);
        Assert.Equal(75m, metrics.RootElement.GetProperty("salaryExactPercent").GetDecimal());
        Assert.Equal(1d, metrics.RootElement.GetProperty("requiredSkillsF1").GetDouble());
        Assert.False(metrics.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal("status=below_threshold", run.Lines[^1]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARequiredSkillsF1Below09ExitsOneWithPassedFalseAndStatusBelowThreshold()
    {
        var dataset = NewDataset(Case("case-1"), Case("case-2"), Case("case-3"), Case("case-4"));
        var outFile = OutFile();
        // Expected {C#, .NET}, extracted {C#, SQL}: one shared of two on each side, F1 = 0.5; mean (1+1+1+0.5)/4 = 0.875.
        var client = Client(
            ("case-1", ScriptedAnswer.Reply(Answer("case-1"))),
            ("case-2", ScriptedAnswer.Reply(Answer("case-2"))),
            ("case-3", ScriptedAnswer.Reply(Answer("case-3"))),
            ("case-4", ScriptedAnswer.Reply(Answer("case-4", skills: new JsonArray("C#", "SQL")))));

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile], client);

        Assert.Equal(1, run.ExitCode);
        using var metrics = Metrics(outFile);
        Assert.Equal(100m, metrics.RootElement.GetProperty("salaryExactPercent").GetDecimal());
        Assert.Equal(0.875d, metrics.RootElement.GetProperty("requiredSkillsF1").GetDouble());
        Assert.False(metrics.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal("status=below_threshold", run.Lines[^1]);
    }

    // ---- AC2: the inclusive cutoffs pass, and scores just below them fail even when rounding hides it ------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASalaryExactRateOfExactly95PassesTheInclusiveThreshold()
    {
        var cases = Enumerable.Range(1, 20).Select(i => Case($"case-{i:00}")).ToArray();
        var dataset = NewDataset(cases);
        var outFile = OutFile();
        var wrongSalary = new JsonArray(new JsonObject
        {
            ["contractType"] = "B2B",
            ["min"] = 999,
            ["max"] = 1500,
            ["currency"] = "PLN",
            ["period"] = "hour",
        });
        var client = Client(cases.Select(c =>
        {
            var id = CaseId(c);
            return id == "case-20"
                ? (id, ScriptedAnswer.Reply(Answer(id, salaryRanges: wrongSalary)))
                : (id, ScriptedAnswer.Reply(Answer(id)));
        }).ToArray());

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile], client);

        Assert.Equal(0, run.ExitCode);
        using var metrics = Metrics(outFile);
        Assert.Equal(95m, metrics.RootElement.GetProperty("salaryExactPercent").GetDecimal());
        Assert.Equal(1d, metrics.RootElement.GetProperty("requiredSkillsF1").GetDouble());
        Assert.True(metrics.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal("status=passed", run.Lines[^1]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARequiredSkillsF1OfExactly09PassesTheInclusiveThreshold()
    {
        var cases = Enumerable.Range(1, 20).Select(i => Case($"case-{i:00}")).ToArray();
        var dataset = NewDataset(cases);
        var outFile = OutFile();
        // Two cases share no skill with the expected set (F1 = 0); the other eighteen are perfect: mean 18/20 = 0.9.
        var client = Client(cases.Select(c =>
        {
            var id = CaseId(c);
            return id is "case-19" or "case-20"
                ? (id, ScriptedAnswer.Reply(Answer(id, skills: new JsonArray("SQL"))))
                : (id, ScriptedAnswer.Reply(Answer(id)));
        }).ToArray());

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile], client);

        Assert.Equal(0, run.ExitCode);
        using var metrics = Metrics(outFile);
        Assert.Equal(100m, metrics.RootElement.GetProperty("salaryExactPercent").GetDecimal());
        Assert.Equal(0.9d, metrics.RootElement.GetProperty("requiredSkillsF1").GetDouble());
        Assert.True(metrics.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal("status=passed", run.Lines[^1]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMeanRequiredSkillsF1OfExactly09FromPartialMatchesPassesTheInclusiveThreshold()
    {
        // Two partial matches: 17 of 20 skills shared (F1 = 17/20) and 19 of 20 (F1 = 19/20). The mathematical
        // mean is exactly 0.9, but a double sum and division yields 0.8999999999999999; the gate must still pass.
        var expected = Enumerable.Range(1, 20).Select(i => $"skill-{i}").ToArray();
        var seventeenShared = new JsonArray(expected.Take(17).Select(s => (JsonNode)s).Append("other-a").Append("other-b").Append("other-c").ToArray());
        var nineteenShared = new JsonArray(expected.Take(19).Select(s => (JsonNode)s).Append("other-a").ToArray());
        var dataset = NewDataset(
            Case("case-1", skills: new JsonArray(expected.Select(s => (JsonNode)s).ToArray())),
            Case("case-2", skills: new JsonArray(expected.Select(s => (JsonNode)s).ToArray())));
        var outFile = OutFile();
        var client = Client(
            ("case-1", ScriptedAnswer.Reply(Answer("case-1", skills: seventeenShared))),
            ("case-2", ScriptedAnswer.Reply(Answer("case-2", skills: nineteenShared))));

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile], client);

        Assert.Equal(0, run.ExitCode);
        using var metrics = Metrics(outFile);
        Assert.Equal(100m, metrics.RootElement.GetProperty("salaryExactPercent").GetDecimal());
        Assert.Equal(0.9d, metrics.RootElement.GetProperty("requiredSkillsF1").GetDouble());
        Assert.True(metrics.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal("status=passed", run.Lines[^1]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARequiredSkillsF1JustBelow09ThatRoundsUpTo09StillExitsOne()
    {
        // Seventeen perfect cases, two with F1 = 0, and one with 1023 of 1024 skills shared on each side
        // (F1 = 2046/2048 = 0.9990234375): mean 17.9990234375/20 = 0.899951171875, below 0.9 but rounded to 0.9000.
        var manySkills = Enumerable.Range(1, 1024).Select(i => $"skill-{i}").ToArray();
        var expectedSkills = new JsonArray(manySkills.Select(s => (JsonNode)s).ToArray());
        var extractedSkills = new JsonArray(manySkills.Take(1023).Select(s => (JsonNode)s).Append("skill-other").ToArray());
        var cases = Enumerable.Range(1, 17).Select(i => Case($"case-{i:00}")).ToList();
        cases.Add(Case("case-18"));
        cases.Add(Case("case-19"));
        cases.Add(Case("case-20", skills: expectedSkills));
        var dataset = NewDataset(cases.ToArray());
        var outFile = OutFile();
        var client = Client(cases.Select(c =>
        {
            var id = CaseId(c);
            return id switch
            {
                "case-18" or "case-19" => (id, ScriptedAnswer.Reply(Answer(id, skills: new JsonArray("SQL")))),
                "case-20" => (id, ScriptedAnswer.Reply(Answer(id, skills: extractedSkills))),
                _ => (id, ScriptedAnswer.Reply(Answer(id))),
            };
        }).ToArray());

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile], client);

        Assert.Equal(1, run.ExitCode);
        using var metrics = Metrics(outFile);
        Assert.Equal(100m, metrics.RootElement.GetProperty("salaryExactPercent").GetDecimal());
        // The JSON holds the measured score the gate used, below the threshold; only stdout rounds for display.
        var storedF1 = metrics.RootElement.GetProperty("requiredSkillsF1").GetDouble();
        Assert.Equal(0.899951171875d, storedF1);
        Assert.True(storedF1 < 0.9d);
        Assert.False(metrics.RootElement.GetProperty("passed").GetBoolean());
        Assert.Contains("required_skills_f1=0.9", run.Lines);
        Assert.Equal("status=below_threshold", run.Lines[^1]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASalaryExactRateJustBelow95ThatRoundsUpTo95StillExitsOne()
    {
        // 18999 of 20000 cases salary-exact: 94.995%, below 95 but rounded to 95.00 for display.
        var directory = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        var lines = new StringBuilder();
        for (var i = 0; i < 20000; i++)
        {
            var wrong = i >= 18999;
            lines.AppendLine(new JsonObject
            {
                ["id"] = $"case-{i}",
                ["payload"] = $"Synthetic offer {i}\nURL: https://example.test/offers/synthetic\n" + (wrong ? "salary-mismatch" : "standard"),
                ["expected"] = new JsonObject
                {
                    ["salaryRanges"] = DefaultSalary(),
                    ["requiredSkills"] = DefaultSkills(),
                },
            }.ToJsonString());
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "cases.jsonl"), lines.ToString());
        var outFile = OutFile();
        var client = new ScriptedChatClient().Respond(user => user.Contains("salary-mismatch", StringComparison.Ordinal)
            ? ScriptedAnswer.Reply(SharedUrlAnswer(101))
            : ScriptedAnswer.Reply(SharedUrlAnswer(100)));

        var run = await RunAsync(["eval", "extraction", "--dataset", directory, "--out", outFile], client);

        Assert.Equal(1, run.ExitCode);
        using var metrics = Metrics(outFile);
        var root = metrics.RootElement;
        Assert.Equal(20000, root.GetProperty("cases").GetInt32());
        // The JSON holds the measured score the gate used, below the threshold; only stdout rounds for display.
        var storedSalary = root.GetProperty("salaryExactPercent").GetDecimal();
        Assert.Equal(94.995m, storedSalary);
        Assert.True(storedSalary < 95m);
        Assert.Equal(1d, root.GetProperty("requiredSkillsF1").GetDouble());
        Assert.False(root.GetProperty("passed").GetBoolean());
        Assert.Contains("salary_exact_percent=95.00", run.Lines);
        Assert.Equal("status=below_threshold", run.Lines[^1]);
    }

    // ---- AC3: failed cases score zero and carry reason counts ----------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnInvalidAnswerOnEveryAttemptAndARequestFailureCountAsFailedCasesWithReasonCodes()
    {
        var dataset = NewDataset(Case("case-ok"), Case("case-bad"), Case("case-throw"));
        var outFile = OutFile();
        var client = Client(
            ("case-ok", ScriptedAnswer.Reply(Answer("case-ok"), 0.001)),
            ("case-bad", ScriptedAnswer.Reply("this is not json", 0.002)),
            ("case-throw", ScriptedAnswer.Throw(new LlmRequestFailedException(503, "synthetic"))));

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile], client);

        Assert.Equal(1, run.ExitCode);
        // The pinned Extraction MaxAttempts is 2: the invalid answer is retried once, the request failure is not.
        Assert.Equal(2, client.CallsFor("case-bad").Count);
        Assert.Single(client.CallsFor("case-throw"));
        using var metrics = Metrics(outFile);
        var root = metrics.RootElement;
        Assert.Equal(3, root.GetProperty("cases").GetInt32());
        Assert.Equal(2, root.GetProperty("failures").GetInt32());
        Assert.Equal(1, root.GetProperty("failureReasons").GetProperty("answer_not_json").GetInt32());
        Assert.Equal(1, root.GetProperty("failureReasons").GetProperty("request_failed").GetInt32());
        // One of three cases exact and one of three F1 = 1: the measured thirds, not display-rounded values.
        Assert.InRange(root.GetProperty("salaryExactPercent").GetDecimal(), 33.3333m, 33.3334m);
        Assert.InRange(root.GetProperty("requiredSkillsF1").GetDouble(), 0.33333d, 0.33334d);
        Assert.Equal(0.005m, root.GetProperty("costUsd").GetDecimal());
        Assert.Equal(0, root.GetProperty("callsWithoutReportedCost").GetInt32());
    }

    // ---- AC4: the pinned config model is the default -------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithoutAModelOverrideEveryCallAndTheMetricsCarryThePinnedExtractionModel()
    {
        var dataset = NewDataset(Case("case-1"), Case("case-2"));
        var outFile = OutFile();
        var client = Client(
            ("case-1", ScriptedAnswer.Reply(Answer("case-1"))),
            ("case-2", ScriptedAnswer.Reply(Answer("case-2"))));
        var pinned = EvalConfig.Load().Models.Extraction;
        string? configuredModel = null;

        var run = await RunAsync(
            ["eval", "extraction", "--dataset", dataset, "--out", outFile],
            client,
            builder => configuredModel = builder.Configuration[LlmOptions.StepModelSetting(LlmSteps.Extraction)]);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(pinned, configuredModel);
        Assert.All(client.Calls, call =>
        {
            var options = Assert.IsType<ChatOptions>(call.Options);
            Assert.Equal(pinned, options.ModelId);
        });
        using var metrics = Metrics(outFile);
        Assert.Equal(pinned, metrics.RootElement.GetProperty("model").GetString());
    }

    // ---- AC5: a valid override reaches the client and only the extraction stage ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AModelOverrideReachesEveryCallAndLeavesTheOtherStagePinsUnchanged()
    {
        var dataset = NewDataset(Case("case-1"));
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));
        var before = EvalConfig.Load();
        string? configuredModel = null;
        string? rankingModel = null;

        var run = await RunAsync(
            ["eval", "extraction", "--dataset", dataset, "--out", outFile, "--model", "vendor-x/model-1"],
            client,
            builder =>
            {
                configuredModel = builder.Configuration[LlmOptions.StepModelSetting(LlmSteps.Extraction)];
                rankingModel = builder.Configuration[LlmOptions.StepModelSetting(LlmSteps.Ranking)];
            });

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("vendor-x/model-1", configuredModel);
        // The appsettings slot stays blank: the override sets only the extraction model.
        Assert.True(string.IsNullOrWhiteSpace(rankingModel));
        Assert.All(client.Calls, call =>
        {
            var options = Assert.IsType<ChatOptions>(call.Options);
            Assert.Equal("vendor-x/model-1", options.ModelId);
        });
        using var metrics = Metrics(outFile);
        Assert.Equal("vendor-x/model-1", metrics.RootElement.GetProperty("model").GetString());
        var after = EvalConfig.Load();
        Assert.Equal(before.Models.Extraction, after.Models.Extraction);
        Assert.Equal(before.Models.Screening, after.Models.Screening);
        Assert.Equal(before.Models.Ranking, after.Models.Ranking);
        Assert.Equal(before.Models.Embeddings, after.Models.Embeddings);
    }

    // ---- AC6: invalid slugs are refused without a trace of the value ----------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("")]
    [InlineData("vendor..x/model")]
    [InlineData("x/../y")]
    [InlineData("https://evil.example/api/v1")]
    [InlineData("vendor/model'")]
    [InlineData("vendor/model;rm")]
    [InlineData("vendor/mödell")]
    [InlineData("vendor/model\n")]
    [InlineData("vendor/model extra")]
    public async Task AnInvalidModelSlugIsRefusedWithoutACallAnOutFileOrTheValueAnywhere(string slug)
    {
        var dataset = NewDataset(Case("case-1"));
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile, "--model", slug], client);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("refused=invalid_model", run.Lines);
        Assert.Empty(client.Calls);
        Assert.False(File.Exists(outFile));
        if (!string.IsNullOrWhiteSpace(slug))
        {
            AssertNoContent(run, slug);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AModelSlugOver100CharactersIsRefused()
    {
        var dataset = NewDataset(Case("case-1"));
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));
        var slug = "vendor/" + new string('a', 94);

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile, "--model", slug], client);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("refused=invalid_model", run.Lines);
        Assert.Empty(client.Calls);
        Assert.False(File.Exists(outFile));
        AssertNoContent(run, slug);
    }

    // ---- AC7: the prompt override ---------------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task APromptOverrideBecomesEveryCallsSystemMessage()
    {
        var dataset = NewDataset(Case("case-1"));
        var outFile = OutFile();
        var promptFile = Path.Combine(_root, "override-prompt.md");
        await File.WriteAllTextAsync(promptFile, "Synthetic eval system prompt.");
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));

        var run = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", outFile, "--prompt", promptFile], client);

        Assert.Equal(0, run.ExitCode);
        Assert.All(client.Calls, call =>
        {
            var system = Assert.Single(call.Messages, m => m.Role == ChatRole.System);
            Assert.Equal("Synthetic eval system prompt.", system.Text);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMissingPromptFileIsRefusedWithoutACall()
    {
        var dataset = NewDataset(Case("case-1"));
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));

        var run = await RunAsync(
            ["eval", "extraction", "--dataset", dataset, "--out", outFile, "--prompt", Path.Combine(_root, "no-such-prompt.md")],
            client);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("refused=prompt_missing", run.Lines);
        Assert.Empty(client.Calls);
        Assert.False(File.Exists(outFile));
    }

    // ---- AC8: dataset and argument refusals ------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMissingDatasetDirectoryIsRefusedWithDatasetMissing()
    {
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));

        var run = await RunAsync(
            ["eval", "extraction", "--dataset", Path.Combine(_root, "no-such-dir"), "--out", outFile],
            client);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("refused=dataset_missing", run.Lines);
        Assert.Empty(client.Calls);
        Assert.False(File.Exists(outFile));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADatasetDirectoryWithoutCasesIsRefusedWithDatasetEmpty()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        var blankLines = Directory.CreateDirectory(Path.Combine(_root, "blank-lines")).FullName;
        await File.WriteAllTextAsync(Path.Combine(blankLines, "cases.jsonl"), "\n  \n");
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));

        foreach (var directory in new[] { empty, blankLines })
        {
            var run = await RunAsync(["eval", "extraction", "--dataset", directory, "--out", outFile], client);

            Assert.Equal(2, run.ExitCode);
            Assert.Contains("refused=dataset_empty", run.Lines);
        }

        Assert.Empty(client.Calls);
        Assert.False(File.Exists(outFile));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("{this is not json")]
    [InlineData("""{"id":"case-1","payload":"text"}""")]
    [InlineData("""{"id":"case-1","payload":"\ud800","expected":{"salaryRanges":[],"requiredSkills":[]}}""")]
    [InlineData("""{"id":"case-1","\ud800":"x","payload":"text","expected":{"salaryRanges":[],"requiredSkills":[]}}""")]
    [InlineData("""{"id":"case-1","payload":"text","expected":{"salaryRanges":[],"requiredSkills":["\ud800"]}}""")]
    public async Task AMalformedDatasetLineIsRefusedWithDatasetInvalid(string line)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, "cases.jsonl"), line + "\n");
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));

        var run = await RunAsync(["eval", "extraction", "--dataset", directory, "--out", outFile], client);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("refused=dataset_invalid", run.Lines);
        Assert.Empty(client.Calls);
        Assert.False(File.Exists(outFile));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MissingRequiredArgumentsAreRefusedWithBadArguments()
    {
        var dataset = NewDataset(Case("case-1"));
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));

        var noDataset = await RunAsync(["eval", "extraction", "--out", OutFile()], client);
        var noOut = await RunAsync(["eval", "extraction", "--dataset", dataset], client);

        foreach (var run in new[] { noDataset, noOut })
        {
            Assert.Equal(2, run.ExitCode);
            Assert.Contains("refused=bad_arguments", run.Lines);
        }

        Assert.Empty(client.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task BlankOrFlagOptionValuesAreRefusedBeforeAnyHostIsBuilt()
    {
        var dataset = NewDataset(Case("case-1"));
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));
        string[][] invocations =
        [
            ["eval", "extraction", "--dataset", dataset, "--out", ""],
            ["eval", "extraction", "--dataset", dataset, "--out", "   "],
            ["eval", "extraction", "--dataset", dataset, "--out", "--model", "vendor-x/model-1"],
            ["eval", "extraction", "--dataset", "", "--out", outFile],
            ["eval", "extraction", "--dataset", "--out", outFile],
            ["eval", "extraction", "--dataset", dataset, "--out"],
        ];

        foreach (var args in invocations)
        {
            var hookCalled = false;
            var run = await RunAsync(args, client, _ => hookCalled = true);

            Assert.Equal(2, run.ExitCode);
            Assert.Contains("refused=bad_arguments", run.Lines);
            Assert.False(hookCalled);
        }

        Assert.Empty(client.Calls);
        Assert.False(File.Exists(outFile));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADatasetReadFailureExitsThreeWithATypeOnlyDiagnostic()
    {
        // A dangling symlink is enumerated as a case file but cannot be read: an I/O failure before any host
        // is built must exit 3 with a type-only diagnostic, never a runtime crash carrying the local path.
        var directory = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        File.CreateSymbolicLink(Path.Combine(directory, "cases.jsonl"), "missing-target.jsonl");
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));

        var run = await RunAsync(["eval", "extraction", "--dataset", directory, "--out", OutFile()], client);

        Assert.Equal(3, run.ExitCode);
        Assert.Contains("status=failed", run.Lines);
        Assert.Contains(nameof(FileNotFoundException), run.StandardError);
        Assert.Empty(client.Calls);
        AssertNoContent(run, directory);
    }

    // ---- AC9: host-setting overrides never reach configuration ------------------------------------------------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("--Llm:BaseUrl=https://evil.example/api/v1")]
    [InlineData("Llm:BaseUrl=https://evil.example/api/v1")]
    public async Task AHostSettingOverrideIsRefusedBeforeAnyHostIsBuilt(string overrideArgument)
    {
        var dataset = NewDataset(Case("case-1"));
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));
        var hookCalled = false;

        var run = await RunAsync(
            ["eval", "extraction", "--dataset", dataset, "--out", outFile, overrideArgument],
            client,
            _ => hookCalled = true);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("refused=bad_arguments", run.Lines);
        Assert.False(hookCalled);
        Assert.Empty(client.Calls);
        Assert.False(File.Exists(outFile));
        AssertNoContent(run, "evil.example");
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("--verbose")]
    [InlineData("--dataset")]
    public async Task UnknownAndRepeatedArgumentsAreRefusedWithBadArguments(string extra)
    {
        var dataset = NewDataset(Case("case-1"));
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));
        string[] args = extra == "--dataset"
            ? ["eval", "extraction", "--dataset", dataset, "--dataset", dataset, "--out", outFile]
            : ["eval", "extraction", "--dataset", dataset, "--out", outFile, extra];

        var run = await RunAsync(args, client);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("refused=bad_arguments", run.Lines);
        Assert.Empty(client.Calls);
        Assert.False(File.Exists(outFile));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AValidRunAddsOnlyTheTwoDocumentedSettingsAndNoBaseUrlFromTheArguments()
    {
        var dataset = NewDataset(Case("case-1"));
        var outFile = OutFile();
        var client = Client(("case-1", ScriptedAnswer.Reply(Answer("case-1"))));
        List<string> memoryKeys = [];
        string? baseUrl = null;

        var run = await RunAsync(
            ["eval", "extraction", "--dataset", dataset, "--out", outFile],
            client,
            builder =>
            {
                baseUrl = builder.Configuration[LlmOptions.BaseUrlSetting];
                memoryKeys = ((IConfigurationRoot)builder.Configuration).Providers
                    .OfType<MemoryConfigurationProvider>()
                    .SelectMany(provider => provider)
                    .Select(pair => pair.Key)
                    .ToList();
            });

        Assert.Equal(0, run.ExitCode);
        Assert.NotEqual("https://evil.example/api/v1", baseUrl);
        // contentRoot is the host builder's own memory key; the eval adds exactly the two documented settings.
        Assert.Equal(
            new[] { LlmOptions.StepModelSetting(LlmSteps.Extraction), "Extraction:MaxAttempts" }.OrderBy(k => k, StringComparer.Ordinal),
            memoryKeys.Where(k => k != "contentRoot").OrderBy(k => k, StringComparer.Ordinal));
    }

    // ---- AC10: no case content or id on any sink, on every path -----------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NoCaseContentOrIdReachesStdoutStderrOrLogsOnPassFailAndRefusalRuns()
    {
        var canary = TelemetryCanary.Create();
        var ids = new[] { "synthetic-case-alpha", "synthetic-case-bravo" };
        var dataset = NewDataset(
            Case(ids[0], payloadExtra: $"Canary {canary.Value}", skills: new JsonArray("C#", canary.Value)),
            Case(ids[1], payloadExtra: $"Canary {canary.Value}", skills: new JsonArray("C#", canary.Value)));
        var passing = Client(
            (ids[0], ScriptedAnswer.Reply(Answer(ids[0], skills: new JsonArray("C#", canary.Value), title: $"Engineer {canary.Value}"))),
            (ids[1], ScriptedAnswer.Reply(Answer(ids[1], skills: new JsonArray("C#", canary.Value), title: $"Engineer {canary.Value}"))));
        var failing = Client(
            (ids[0], ScriptedAnswer.Reply(Answer(ids[0], skills: new JsonArray("C#", canary.Value), title: $"Engineer {canary.Value}"))),
            (ids[1], ScriptedAnswer.Reply(Answer(ids[1], skills: new JsonArray("SQL"), title: $"Engineer {canary.Value}"))));

        var pass = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", OutFile()], passing);
        var fail = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", OutFile()], failing);
        var refusal = await RunAsync(["eval", "extraction", "--dataset", dataset, "--out", OutFile(), "--model", "not a slug"], passing);

        Assert.Equal(0, pass.ExitCode);
        Assert.Equal(1, fail.ExitCode);
        Assert.Equal(2, refusal.ExitCode);
        foreach (var run in new[] { pass, fail, refusal })
        {
            AssertNoContent(run, [canary.Value, .. ids]);
        }
    }

    // ---- arrangement ------------------------------------------------------------------------------------------------------

    private sealed record EvalRun(int ExitCode, string StandardOutput, string StandardError, IReadOnlyCollection<CapturedLogEntry> Logs)
    {
        public IReadOnlyList<string> Lines => StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
    }

    private static async Task<EvalRun> RunAsync(string[] args, ScriptedChatClient client, Action<HostApplicationBuilder>? hook = null)
    {
        using var console = new CapturedConsole();
        var logs = new CollectingLoggerProvider();
        var exitCode = await WorkerHost.RunAsync(args, builder =>
        {
            builder.Services.AddSingleton<ILoggerProvider>(logs);
            builder.Services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, client);
            hook?.Invoke(builder);
        });
        return new EvalRun(exitCode, console.StandardOutput, console.StandardError, logs.Entries);
    }

    private static void AssertNoContent(EvalRun run, params string[] forbidden)
    {
        foreach (var text in forbidden)
        {
            Assert.DoesNotContain(text, run.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain(text, run.StandardError, StringComparison.Ordinal);
            Assert.All(run.Logs, entry => Assert.DoesNotContain(text, string.Join('\n', entry.AllText()), StringComparison.Ordinal));
        }
    }

    private string NewDataset(params JsonObject[] cases)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllLines(Path.Combine(directory, "cases.jsonl"), cases.Select(c => c.ToJsonString()));
        return directory;
    }

    private string OutFile() => Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json");

    private static JsonDocument Metrics(string path) => JsonDocument.Parse(File.ReadAllText(path));

    private static ScriptedChatClient Client(params (string Id, ScriptedAnswer Answer)[] scripts)
    {
        var client = new ScriptedChatClient();
        foreach (var (id, answer) in scripts)
        {
            client.On(id, answer);
        }

        return client;
    }

    private static JsonObject Case(string id, string? payloadExtra = null, JsonArray? salaryRanges = null, JsonArray? skills = null) => new()
    {
        ["id"] = id,
        ["payload"] = $"Synthetic offer {id}\nURL: https://example.test/offers/{id}\n{payloadExtra ?? "A made-up offer for tests."}",
        ["expected"] = new JsonObject
        {
            ["salaryRanges"] = salaryRanges ?? DefaultSalary(),
            ["requiredSkills"] = skills ?? DefaultSkills(),
        },
    };

    private static JsonArray DefaultSalary() =>
    [
        new JsonObject
        {
            ["contractType"] = "B2B",
            ["min"] = 100,
            ["max"] = 150,
            ["currency"] = "PLN",
            ["period"] = "hour",
        },
    ];

    private static JsonArray DefaultSkills() => ["C#", ".NET"];

    private static string CaseId(JsonObject case_) => case_["id"]?.GetValue<string>() ?? string.Empty;

    private static string SharedUrlAnswer(decimal min) => new JsonObject
    {
        ["title"] = "Synthetic Engineer",
        ["company"] = "Synthetic Company",
        ["seniority"] = "senior",
        ["contractTypes"] = new JsonArray("B2B"),
        ["salaryRanges"] = new JsonArray(new JsonObject
        {
            ["contractType"] = "B2B",
            ["min"] = min,
            ["max"] = 150,
            ["currency"] = "PLN",
            ["period"] = "hour",
        }),
        ["workMode"] = "remote",
        ["locations"] = new JsonArray("Invented City"),
        ["requiredSkills"] = DefaultSkills(),
        ["niceToHaveSkills"] = new JsonArray(),
        ["postedDate"] = null,
        ["url"] = "https://example.test/offers/synthetic",
    }.ToJsonString();

    private static string Answer(string id, JsonArray? salaryRanges = null, JsonArray? skills = null, string? title = null) => new JsonObject
    {
        ["title"] = title ?? "Synthetic Engineer",
        ["company"] = "Synthetic Company",
        ["seniority"] = "senior",
        ["contractTypes"] = new JsonArray("B2B"),
        ["salaryRanges"] = salaryRanges ?? DefaultSalary(),
        ["workMode"] = "remote",
        ["locations"] = new JsonArray("Invented City"),
        ["requiredSkills"] = skills ?? DefaultSkills(),
        ["niceToHaveSkills"] = new JsonArray(),
        ["postedDate"] = null,
        ["url"] = $"https://example.test/offers/{id}",
    }.ToJsonString();
}
