using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace JobRadar.Api.Tests.Scripts;

/// <summary>
/// scripts/eval-workflow.py, the trusted helper of the automatic eval workflow, runs in a temporary main-like layout
/// against a stub <c>gh</c> that answers synthetic GitHub API responses and a stub <c>dotnet</c> that stands in for the
/// eval runners (it records its argv and writes the metrics a test chooses). No credentials, network or paid calls.
/// </summary>
public sealed partial class EvalWorkflowTests
{
    private const string Repo = "owner/job-radar";
    private const string ConfigPath = "src/JobRadar.Worker/Evals/eval-config.json";
    private const string RankingPrompt = "src/JobRadar.Core/Ranking/Prompts/ranking.md";
    private const string ScreeningPrompt = "src/JobRadar.Core/Ranking/Prompts/screening.md";
    private const string ExtractionPrompt = "src/JobRadar.Core/Extraction/Prompts/extraction.md";
    private static readonly string BaseSha = new('b', 40);
    private static readonly string HeadSha = new('c', 40);

    [PythonFact]
    public void APromptOnlyPrRunsBothEvalsWithTheCandidatePromptAndPostsOneMetricsComment()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(RankingPrompt, "modified")], files: new() { [RankingPrompt] = "Candidate ranking prompt." });
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var run = layout.Run("run");

        Assert.Equal(0, run.ExitCode);
        var extraction = Assert.Single(run.Runner("extraction"));
        var ranking = Assert.Single(run.Runner("ranking"));
        Assert.DoesNotContain("--prompt", extraction);
        Assert.DoesNotContain("--model", extraction);
        Assert.Equal("Candidate ranking prompt.", File.ReadAllText(ValueOf(ranking, "--ranking-prompt")));
        Assert.DoesNotContain("--screening-prompt", ranking);
        Assert.DoesNotContain(ranking, a => a.EndsWith("-model", StringComparison.Ordinal));
        var comment = Assert.Single(run.Comments);
        Assert.Contains(HeadSha, comment, StringComparison.Ordinal);
        Assert.Contains("ranking prompt", comment, StringComparison.Ordinal);
        Assert.Contains("| precisionAt5 | 0.8 |", comment, StringComparison.Ordinal);
        Assert.Contains("| salaryExactPercent | 97.5 |", comment, StringComparison.Ordinal);
    }

    [PythonFact]
    public void APromptOnlyPrIsClassifiedEligibleWithoutAComment()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(ExtractionPrompt, "modified")], files: new() { [ExtractionPrompt] = "Candidate extraction prompt." });

        var run = layout.Run("classify");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("decision=eligible", run.Output);
        Assert.Empty(run.Comments);
        Assert.Empty(run.Runners);
    }

    [PythonTheory]
    [InlineData("extraction", "extraction", "--model")]
    [InlineData("screening", "ranking", "--screening-model")]
    [InlineData("ranking", "ranking", "--ranking-model")]
    [InlineData("embeddings", "ranking", "--embedding-model")]
    public void ASingleModelChangeReachesOnlyItsOwnStage(string stage, string runner, string flag)
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(ConfigPath, "modified")], files: new() { [ConfigPath] = layout.ConfigWithModel(stage, "vendor-x/candidate-1") });
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var run = layout.Run("run");

        Assert.Equal(0, run.ExitCode);
        var calls = run.Runners;
        Assert.Equal(2, calls.Count);
        var modelFlags = calls.SelectMany(args => args.Where(a => a is "--model" or "--screening-model" or "--ranking-model" or "--embedding-model")).ToList();
        Assert.Equal([flag], modelFlags);
        Assert.Equal("vendor-x/candidate-1", ValueOf(Assert.Single(run.Runner(runner)), flag));
        Assert.Contains($"{stage} model `vendor-x/candidate-1`", Assert.Single(run.Comments), StringComparison.Ordinal);
    }

    [PythonFact]
    public void APromptAndModelChangeTogetherIsStillAnEvalInputOnlyPr()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(
            changes: [(ScreeningPrompt, "modified"), (ConfigPath, "modified")],
            files: new() { [ScreeningPrompt] = "Candidate screening prompt.", [ConfigPath] = layout.ConfigWithModel("screening", "vendor-x/cheap-2") });
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var run = layout.Run("run");

        Assert.Equal(0, run.ExitCode);
        var ranking = Assert.Single(run.Runner("ranking"));
        Assert.Equal("Candidate screening prompt.", File.ReadAllText(ValueOf(ranking, "--screening-prompt")));
        Assert.Equal("vendor-x/cheap-2", ValueOf(ranking, "--screening-model"));
    }

    [PythonFact]
    public void EveryApiReadIsPinnedToTheEventsBaseAndHeadShas()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(RankingPrompt, "modified")], files: new() { [RankingPrompt] = "Candidate at the event head." });
        // A later push moved the branch; its tree answers only if something asked for the branch instead of the SHA.
        layout.Api("repos/owner/job-radar/git/trees/refs/heads/feature?recursive=1", """{"truncated": false, "tree": []}""");
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var run = layout.Run("run");

        Assert.Equal(0, run.ExitCode);
        var reads = run.ApiCalls.Where(c => !c.Contains("POST", StringComparison.Ordinal)).ToList();
        Assert.Contains($"api repos/{Repo}/compare/{BaseSha}...{HeadSha}", reads);
        Assert.Contains($"api repos/{Repo}/git/trees/{HeadSha}?recursive=1", reads);
        Assert.All(reads, c => Assert.True(c.Contains(HeadSha, StringComparison.Ordinal) || c.Contains("/git/blobs/", StringComparison.Ordinal), c));
        Assert.Contains($"Head commit: `{HeadSha}`", Assert.Single(run.Comments), StringComparison.Ordinal);
    }

    [PythonFact]
    public void AnIncompleteComparisonRefusesWithoutRunningAnEval()
    {
        using var layout = new EvalLayout();
        var changes = Enumerable.Range(0, 300).Select(i => ($"src/JobRadar.Core/Ranking/Prompts/p{i}.md", "added")).ToArray();
        layout.PullRequest(changes: changes, files: []);

        var classify = layout.Run("classify");
        var run = layout.Run("run");

        Assert.Equal(1, classify.ExitCode);
        Assert.Equal("decision=refused", classify.Output);
        Assert.Contains("comparison_incomplete", Assert.Single(classify.Comments), StringComparison.Ordinal);
        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Runners);
    }

    [PythonFact]
    public void ACandidateThatCannotBeRetrievedRefusesWithoutRunningAnEval()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(RankingPrompt, "modified")], files: [], omitBlobs: true);
        layout.Api($"repos/{Repo}/git/trees/{HeadSha}?recursive=1",
            $$"""{"truncated": false, "tree": [{"path": "{{RankingPrompt}}", "mode": "100644", "sha": "{{new string('d', 40)}}"}]}""");

        var run = layout.Run("run");

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Runners);
    }

    [PythonFact]
    public void AMixedPrGetsASkipCommentPointingToTheManualWorkflowAndNoEval()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(RankingPrompt, "modified"), ("src/JobRadar.Core/Ranking/RankingJob.cs", "modified")], files: new() { [RankingPrompt] = "x" });

        var classify = layout.Run("classify");
        var run = layout.Run("run");

        Assert.Equal(0, classify.ExitCode);
        Assert.Equal("decision=skip", classify.Output);
        var comment = Assert.Single(classify.Comments);
        Assert.Contains(".github/workflows/eval-dispatch.yml", comment, StringComparison.Ordinal);
        Assert.Contains(HeadSha, comment, StringComparison.Ordinal);
        Assert.NotEqual(0, run.ExitCode);
        Assert.Empty(run.Runners);
    }

    [PythonFact]
    public void AnUnrelatedOnlyPrGetsNoEvalAndNoComment()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [("README.md", "modified")], files: []);

        var classify = layout.Run("classify");

        Assert.Equal(0, classify.ExitCode);
        Assert.Equal("decision=none", classify.Output);
        Assert.Empty(classify.Comments);
        Assert.Empty(classify.Runners);
    }

    [PythonTheory]
    [InlineData("{\"models\": ")]
    [InlineData("[]")]
    [InlineData("{\"models\": {\"extraction\": \"a/b\", \"extraction\": \"a/c\"}}")]
    public void AMalformedCandidateConfigIsRefused(string config)
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(ConfigPath, "modified")], files: new() { [ConfigPath] = config });

        var run = layout.Run("classify");

        Assert.Equal(1, run.ExitCode);
        Assert.Equal("decision=refused", run.Output);
        Assert.Empty(run.Runners);
    }

    [PythonTheory]
    [InlineData("pipeline.prefilter.topN", "1")]
    [InlineData("thresholds.rankingPrecisionAt5", "0")]
    [InlineData("prompts.ranking", "\"other/Prompts/ranking.md\"")]
    [InlineData("pipeline.ranking.maxAttempts", "5")]
    public void ACandidateConfigWithANonModelChangeIsRefusedAndNothingIsApplied(string setting, string value)
    {
        using var layout = new EvalLayout();
        var config = JsonNode.Parse(layout.MainConfig)!;
        var parts = setting.Split('.');
        var node = config;
        foreach (var part in parts[..^1])
        {
            node = node[part]!;
        }

        node[parts[^1]] = JsonNode.Parse(value);
        layout.PullRequest(changes: [(ConfigPath, "modified")], files: new() { [ConfigPath] = config.ToJsonString() });

        var classify = layout.Run("classify");
        var run = layout.Run("run");

        Assert.Equal(1, classify.ExitCode);
        Assert.Contains("config_non_model_change", Assert.Single(classify.Comments), StringComparison.Ordinal);
        Assert.Empty(run.Runners);
    }

    // The same cases as tests/JobRadar.Worker.Tests/Evals/EvalConfigTests.cs (ModelSlug), for a tracked concrete pin.
    [PythonTheory]
    [InlineData("vendor-x/model-1")]
    [InlineData("a/b")]
    [InlineData("openai/gpt-4o-mini")]
    [InlineData("vendor/model:free")]
    public void AConcreteSlugInTheGrammarIsAccepted(string slug)
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(ConfigPath, "modified")], files: new() { [ConfigPath] = layout.ConfigWithModel("ranking", slug) });

        var run = layout.Run("classify");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("decision=eligible", run.Output);
    }

    [PythonTheory]
    [InlineData("")]
    [InlineData("ab")]
    [InlineData("vendor/")]
    [InlineData("/model")]
    [InlineData("Vendor/model")]
    [InlineData("vendor/model extra")]
    [InlineData("vendor..x/model")]
    [InlineData("x/../y")]
    [InlineData("https://evil.example/api/v1")]
    [InlineData("vendor/mödell")]
    [InlineData("vendor/model\n")]
    [InlineData("vendor/model:Free")]
    [InlineData("@preset/name")]
    public void ASlugOutsideTheConcretePinGrammarIsRefusedWithAContentFreeReason(string slug)
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(ConfigPath, "modified")], files: new() { [ConfigPath] = layout.ConfigWithModel("screening", slug) });

        var run = layout.Run("classify");

        Assert.Equal(1, run.ExitCode);
        var comment = Assert.Single(run.Comments);
        Assert.Contains("config_invalid_model", comment, StringComparison.Ordinal);
        if (slug.Length >= 3)
        {
            Assert.DoesNotContain(slug.Trim(), comment, StringComparison.Ordinal);
        }

        Assert.Empty(run.Runners);
    }

    [PythonFact]
    public void ASlugLongerThan100CharactersIsRefused()
    {
        using var layout = new EvalLayout();
        var slug = "v/" + new string('m', 99);
        layout.PullRequest(changes: [(ConfigPath, "modified")], files: new() { [ConfigPath] = layout.ConfigWithModel("ranking", slug) });

        Assert.Equal(1, layout.Run("classify").ExitCode);
    }

    [PythonFact]
    public void ANonStringModelValueIsRefused()
    {
        using var layout = new EvalLayout();
        var config = JsonNode.Parse(layout.MainConfig)!;
        config["models"]!["embeddings"] = 42;
        layout.PullRequest(changes: [(ConfigPath, "modified")], files: new() { [ConfigPath] = config.ToJsonString() });

        var run = layout.Run("classify");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("config_invalid_model", Assert.Single(run.Comments), StringComparison.Ordinal);
    }

    [PythonFact]
    public void ADeletedPinnedPromptIsRefused()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(RankingPrompt, "removed")], files: []);

        var run = layout.Run("run");

        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Runners);
    }

    [PythonFact]
    public void APinnedPromptReplacedBySymlinkIsRefused()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(RankingPrompt, "modified")], files: new() { [RankingPrompt] = "/etc/passwd" }, mode: "120000");

        var classify = layout.Run("classify");

        Assert.Equal(1, classify.ExitCode);
        Assert.Contains("pinned_prompt_not_regular_file", Assert.Single(classify.Comments), StringComparison.Ordinal);
        Assert.Empty(classify.Runners);
    }

    [PythonFact]
    public void AThresholdMissPostsTheMetricsAndLeavesTheWorkflowFailed()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(RankingPrompt, "modified")], files: new() { [RankingPrompt] = "p" });
        layout.RunnerResults(extractionExit: 0, rankingExit: 1);

        var run = layout.Run("run");

        Assert.Equal(1, run.ExitCode);
        var comment = Assert.Single(run.Comments);
        Assert.Contains("Ranking eval: below threshold", comment, StringComparison.Ordinal);
        Assert.Contains("| precisionAt5 | 0.8 |", comment, StringComparison.Ordinal);
        Assert.Contains("Extraction eval: passed", comment, StringComparison.Ordinal);
    }

    [PythonFact]
    public void ARunnerErrorWithoutMetricsStillRunsTheOtherEvalAndLeavesTheWorkflowFailed()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(ExtractionPrompt, "modified")], files: new() { [ExtractionPrompt] = "p" });
        layout.RunnerResults(extractionExit: 3, rankingExit: 0, extractionMetrics: false);

        var run = layout.Run("run");

        Assert.Equal(1, run.ExitCode);
        Assert.Equal(2, run.Runners.Count);
        var comment = Assert.Single(run.Comments);
        Assert.Contains("Extraction eval: operational failure\n\nMetrics unavailable.", comment, StringComparison.Ordinal);
        Assert.Contains("| precisionAt5 | 0.8 |", comment, StringComparison.Ordinal);
    }

    [PythonFact]
    public void TheCommentPublishesOnlyAllowlistedAggregateMetrics()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(RankingPrompt, "modified")], files: new() { [RankingPrompt] = "p" });
        layout.RunnerResults(extractionExit: 0, rankingExit: 0, extraMetric: "case-42 private offer text");

        var run = layout.Run("run");

        Assert.Equal(0, run.ExitCode);
        var comment = Assert.Single(run.Comments);
        Assert.DoesNotContain("case-42", comment, StringComparison.Ordinal);
        Assert.DoesNotContain("perCase", comment, StringComparison.Ordinal);
        Assert.DoesNotContain("Candidate", comment, StringComparison.Ordinal);
    }

    [PythonFact]
    public void TheEvalKeyReachesOnlyTheRunnersAndTheGitHubTokenOnlyTheApiCalls()
    {
        using var layout = new EvalLayout();
        layout.PullRequest(changes: [(RankingPrompt, "modified")], files: new() { [RankingPrompt] = "p" });
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var run = layout.Run("run");

        Assert.Equal(0, run.ExitCode);
        Assert.All(run.ApiCallLines, c => Assert.EndsWith("key=unset token=set", c, StringComparison.Ordinal));
        Assert.All(run.RunnerLines, c => Assert.EndsWith("key=set token=unset", c, StringComparison.Ordinal));
    }

    private static string ValueOf(IReadOnlyList<string> args, string flag)
    {
        var index = args.ToList().IndexOf(flag);
        Assert.True(index >= 0 && index + 1 < args.Count, $"{flag} missing in: {string.Join(' ', args)}");
        return args[index + 1];
    }

    private sealed record HelperRun(int ExitCode, string Output, IReadOnlyList<string> ApiCallLines, IReadOnlyList<string> RunnerLines, IReadOnlyList<string> Comments, string Stdout = "")
    {
        public IReadOnlyList<string> ApiCalls =>
            [.. ApiCallLines.Select(line => line[..line.LastIndexOf(" | ", StringComparison.Ordinal)])];

        public IReadOnlyList<IReadOnlyList<string>> Runners =>
            [.. RunnerLines.Select(line => (IReadOnlyList<string>)line[..line.LastIndexOf(" | ", StringComparison.Ordinal)].Split('\u001f'))];

        public IReadOnlyList<IReadOnlyList<string>> Runner(string name) =>
            [.. Runners.Where(args => args.Count > 3 && args[2] == "eval" && args[3] == name)];
    }

    /// <summary>A throwaway main-like layout with the helper, main's eval config and stub gh and dotnet on PATH.</summary>
    private sealed partial class EvalLayout : IDisposable
    {
        private readonly string _bin;
        private readonly string _api;
        private readonly string _comments;
        private readonly string _log;
        private readonly string _runnerLog;
        private readonly string _results;

        public EvalLayout()
        {
            Root = Path.Combine(Path.GetTempPath(), $"eval-workflow-{Guid.NewGuid():N}");
            var repo = SmokeRepo.FindRepoRoot();
            Directory.CreateDirectory(Path.Combine(Root, "scripts"));
            File.Copy(Path.Combine(repo, "scripts", "eval-workflow.py"), Path.Combine(Root, "scripts", "eval-workflow.py"));
            Directory.CreateDirectory(Path.Combine(Root, Path.GetDirectoryName(ConfigPath)!));
            MainConfig = File.ReadAllText(Path.Combine(repo, ConfigPath));
            File.WriteAllText(Path.Combine(Root, ConfigPath), MainConfig);
            foreach (var prompt in new[] { RankingPrompt, ScreeningPrompt, ExtractionPrompt })
            {
                Directory.CreateDirectory(Path.Combine(Root, Path.GetDirectoryName(prompt)!));
                File.Copy(Path.Combine(repo, prompt), Path.Combine(Root, prompt));
            }

            _bin = Path.Combine(Root, ".stub-bin");
            _api = Path.Combine(Root, ".stub-api");
            _comments = Path.Combine(Root, ".stub-comments");
            _results = Path.Combine(Root, ".stub-results");
            _log = Path.Combine(Root, ".stub-gh.log");
            _runnerLog = Path.Combine(Root, ".stub-dotnet.log");
            foreach (var dir in new[] { _bin, _api, _comments, _results })
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(_log, string.Empty);
            File.WriteAllText(_runnerLog, string.Empty);
            const string secrets = """
                key=unset; token=unset
                [[ -n "${Llm__ApiKey:-}" ]] && key=set
                [[ -n "${GH_TOKEN:-}${GITHUB_TOKEN:-}" ]] && token=set
                """;
            // gh api <endpoint> answers with the fixture file for that endpoint (exit 1 when none);
            // gh api -X POST .../comments --input <file> stores the posted comment.
            Stub("gh", secrets + """

                echo "$* | key=$key token=$token" >> "$STUB_GH_LOG"
                if [[ "$2" == "-X" ]]; then
                  n=$(ls "$STUB_COMMENTS" | wc -l)
                  cp "$6" "$STUB_COMMENTS/$n.json"
                  exit 0
                fi
                file="$STUB_API/$(printf '%s' "$2" | tr -c 'A-Za-z0-9' '_')"
                [[ -f "$file" ]] || exit 1
                cat "$file"
                """);
            // dotnet <dll> eval <runner> ... --out <file>: records argv (unit-separated), writes the chosen metrics
            // file and exits with the chosen code.
            Stub("dotnet", secrets + """

                (IFS=$'\x1f'; echo "dotnet$IFS$* | key=$key token=$token") >> "$STUB_RUNNER_LOG"
                runner="$3"; out=""
                while [[ $# -gt 0 ]]; do [[ "$1" == "--out" ]] && out="$2"; shift; done
                [[ -f "$STUB_RESULTS/$runner.json" ]] && cp "$STUB_RESULTS/$runner.json" "$out"
                [[ -f "$STUB_RESULTS/$runner.api" ]] && cp "$STUB_RESULTS/$runner.api" "$(cat "$STUB_RESULTS/$runner.api-target")"
                exit "$(cat "$STUB_RESULTS/$runner.exit" 2>/dev/null || echo 3)"
                """);
        }

        public string Root { get; }

        public string MainConfig { get; }

        public string ConfigWithModel(string stage, string slug)
        {
            var config = JsonNode.Parse(MainConfig)!;
            config["models"]![stage] = slug;
            return config.ToJsonString();
        }

        public void Api(string endpoint, string body) =>
            File.WriteAllText(Path.Combine(_api, NonAlphanumeric().Replace(endpoint, "_")), body);

        /// <summary>The comparison for BaseSha...HeadSha, the head tree and one blob per candidate file.</summary>
        public void PullRequest((string Path, string Status)[] changes, Dictionary<string, string> files, string mode = "100644", bool omitBlobs = false)
        {
            var compareFiles = new JsonArray();
            foreach (var (path, status) in changes)
            {
                compareFiles.Add(new JsonObject { ["filename"] = path, ["status"] = status });
            }

            Api($"repos/{Repo}/compare/{BaseSha}...{HeadSha}", new JsonObject { ["files"] = compareFiles }.ToJsonString());
            var tree = new JsonArray();
            var index = 0;
            foreach (var (path, content) in files)
            {
                var sha = (index++).ToString("x40", System.Globalization.CultureInfo.InvariantCulture);
                tree.Add(new JsonObject { ["path"] = path, ["mode"] = path == ConfigPath ? "100644" : mode, ["type"] = "blob", ["sha"] = sha });
                if (!omitBlobs)
                {
                    Api($"repos/{Repo}/git/blobs/{sha}", new JsonObject
                    {
                        ["encoding"] = "base64",
                        ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)),
                    }.ToJsonString());
                }
            }

            Api($"repos/{Repo}/git/trees/{HeadSha}?recursive=1", new JsonObject { ["truncated"] = false, ["tree"] = tree }.ToJsonString());
        }

        /// <summary>
        /// The pull request at <c>pulls/7</c> and its head tree at HeadSha: every pinned prompt (main's text unless
        /// <paramref name="files"/> overrides it) and the eval config (main's unless overridden). A null value drops the file.
        /// </summary>
        public void ManualPullRequest(Dictionary<string, string?> files, string state = "open", string headRepo = Repo, string? headSha = null)
        {
            var tree = new Dictionary<string, string>();
            foreach (var path in new[] { ConfigPath, RankingPrompt, ScreeningPrompt, ExtractionPrompt })
            {
                var content = files.TryGetValue(path, out var given) ? given : File.ReadAllText(Path.Combine(Root, path));
                if (content is not null)
                {
                    tree[path] = content;
                }
            }

            PullRequest(changes: [], files: tree);
            Api($"repos/{Repo}/pulls/7", PullJson(state, headRepo, headSha ?? HeadSha));
        }

        public static string PullJson(string state, string headRepo, string headSha) => new JsonObject
        {
            ["number"] = 7,
            ["state"] = state,
            ["head"] = new JsonObject { ["sha"] = headSha, ["repo"] = new JsonObject { ["full_name"] = headRepo } },
        }.ToJsonString();

        /// <summary>The PR's head moves to another commit while the named runner runs.</summary>
        public void HeadMovesDuring(string runner)
        {
            File.WriteAllText(Path.Combine(_results, $"{runner}.api"), PullJson("open", Repo, new string('e', 40)));
            File.WriteAllText(Path.Combine(_results, $"{runner}.api-target"), Path.Combine(_api, NonAlphanumeric().Replace($"repos/{Repo}/pulls/7", "_")));
        }

        public void RunnerResults(int extractionExit, int rankingExit, bool extractionMetrics = true, string? extraMetric = null)
        {
            File.WriteAllText(Path.Combine(_results, "extraction.exit"), extractionExit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.WriteAllText(Path.Combine(_results, "ranking.exit"), rankingExit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (extractionMetrics)
            {
                File.WriteAllText(Path.Combine(_results, "extraction.json"), """
                    {"cases": 100, "salaryExactPercent": 97.5, "requiredSkillsF1": 0.93, "failures": 0, "failureReasons": {},
                     "costUsd": 0.12, "callsWithoutReportedCost": 0, "model": "google/gemini-2.5-flash", "passed": true}
                    """);
            }

            var ranking = JsonNode.Parse("""
                {"mode": "gate", "cases": 40, "precisionAt5": 0.8, "thumbsUpInTop5": 4, "thumbsUpCutByPrefilter": 0,
                 "thumbsUpCutByHardFilter": 1, "thumbsUpCutByScreening": 0, "scored": 20, "failed": 0, "costUsd": 0.3,
                 "callsWithoutReportedCost": 0, "models": {"extraction": "google/gemini-2.5-flash",
                 "screening": "google/gemini-2.5-flash-lite", "ranking": "anthropic/claude-sonnet-4.5",
                 "embeddings": "openai/text-embedding-3-small"}, "prefilterTopN": 50, "threshold": 0.6, "passed": true}
                """)!;
            if (extraMetric is not null)
            {
                ranking["perCase"] = new JsonArray(extraMetric);
                ranking["models"]!["note"] = extraMetric;
            }

            File.WriteAllText(Path.Combine(_results, "ranking.json"), ranking.ToJsonString());
        }

        public HelperRun Run(string command, string prNumber = "7", string? headSha = null)
        {
            foreach (var file in Directory.GetFiles(_comments))
            {
                File.Delete(file);
            }

            File.WriteAllText(_log, string.Empty);
            File.WriteAllText(_runnerLog, string.Empty);
            var output = Path.Combine(Root, ".github-output");
            File.WriteAllText(output, string.Empty);
            var scratch = Path.Combine(Root, ".scratch");
            List<string> args = ["-I", Path.Combine("scripts", "eval-workflow.py"), command, "--scratch", scratch];
            if (command is "run" or "manual-run")
            {
                args.AddRange(["--worker", "worker/JobRadar.Worker.dll", "--extraction-dataset", "evals/extraction",
                    "--ranking-dataset", "evals/ranking", "--profile", "evals/ranking/profile.md"]);
            }

            var start = new ProcessStartInfo("python3", args)
            {
                WorkingDirectory = Root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["PATH"] = $"{_bin}:{Environment.GetEnvironmentVariable("PATH")}";
            start.Environment["STUB_GH_LOG"] = _log;
            start.Environment["STUB_RUNNER_LOG"] = _runnerLog;
            start.Environment["STUB_API"] = _api;
            start.Environment["STUB_COMMENTS"] = _comments;
            start.Environment["STUB_RESULTS"] = _results;
            start.Environment["GITHUB_OUTPUT"] = output;
            start.Environment["GITHUB_REPOSITORY"] = Repo;
            start.Environment["EVAL_PR_NUMBER"] = prNumber;
            start.Environment["EVAL_BASE_SHA"] = BaseSha;
            start.Environment["EVAL_HEAD_SHA"] = headSha ?? HeadSha;
            start.Environment["GH_TOKEN"] = string.Concat("synthetic", "-gh");
            start.Environment.Remove("GITHUB_TOKEN");
            if (command is "run" or "manual-run")
            {
                start.Environment["Llm__ApiKey"] = string.Concat("synthetic", "-eval");
            }
            else
            {
                start.Environment.Remove("Llm__ApiKey");
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("python3 did not start");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("eval-workflow.py did not finish within 60 s");
            }

            process.WaitForExit();
            _ = stderr.Result;
            var comments = Directory.GetFiles(_comments).Order(StringComparer.Ordinal)
                .Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.GetProperty("body").GetString() ?? string.Empty)
                .ToList();
            return new HelperRun(process.ExitCode, File.ReadAllText(output).Trim(), File.ReadAllLines(_log), File.ReadAllLines(_runnerLog), comments, stdout.Result);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private void Stub(string name, string body)
        {
            var path = Path.Combine(_bin, name);
            File.WriteAllText(path, "#!/usr/bin/env bash\n" + body + "\n");
            if (OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("the stubs are bash scripts");
            }

            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        [GeneratedRegex("[^A-Za-z0-9]")]
        private static partial Regex NonAlphanumeric();
    }

    private static class SmokeRepo
    {
        public static string FindRepoRoot()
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
    }

    private static string? PythonSkipReason() =>
        !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() ? "the helper's stubs are bash scripts (Linux and macOS only)"
        : !File.Exists("/bin/bash") && !File.Exists("/usr/bin/bash") ? "bash is not installed"
        : !(Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, "python3"))) ? "python3 is not installed"
        : null;

    /// <summary>A fact skipped only where bash or python3 isn't installed.</summary>
    private sealed class PythonFactAttribute : FactAttribute
    {
        public PythonFactAttribute() => Skip = PythonSkipReason();
    }

    /// <summary>A theory skipped only where bash or python3 isn't installed.</summary>
    private sealed class PythonTheoryAttribute : TheoryAttribute
    {
        public PythonTheoryAttribute() => Skip = PythonSkipReason();
    }
}
