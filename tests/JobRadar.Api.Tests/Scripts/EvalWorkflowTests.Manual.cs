namespace JobRadar.Api.Tests.Scripts;

/// <summary>
/// The manual dispatch (#123) of scripts/eval-workflow.py: <c>manual-check</c> guards a dispatched PR number and
/// reviewed head SHA before any eval credential is used, and <c>manual-run</c> runs main's eval runners with the PR's
/// prompt files and model pins at that SHA, read as data.
/// </summary>
public sealed partial class EvalWorkflowTests
{
    private const string HeadMoved = "head_moved: the PR head is no longer the reviewed commit; review the new head and dispatch again";

    [PythonFact]
    public void AManualDispatchAtTheReviewedHeadRunsBothEvalsWithThePrsPromptsAndModelsAndPostsMetrics()
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest(new()
        {
            [RankingPrompt] = "PR ranking prompt.",
            [ConfigPath] = layout.ConfigWithModel("ranking", "vendor-x/strong-2"),
        });
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var run = layout.Run("manual-run");

        Assert.Equal(0, run.ExitCode);
        var extraction = Assert.Single(run.Runner("extraction"));
        var ranking = Assert.Single(run.Runner("ranking"));
        Assert.Equal("PR ranking prompt.", File.ReadAllText(ValueOf(ranking, "--ranking-prompt")));
        Assert.Equal(File.ReadAllText(Path.Combine(layout.Root, ScreeningPrompt)), File.ReadAllText(ValueOf(ranking, "--screening-prompt")));
        Assert.Equal(File.ReadAllText(Path.Combine(layout.Root, ExtractionPrompt)), File.ReadAllText(ValueOf(extraction, "--prompt")));
        Assert.Equal("vendor-x/strong-2", ValueOf(ranking, "--ranking-model"));
        var comment = Assert.Single(run.Comments);
        Assert.Contains("### Manual eval results", comment, StringComparison.Ordinal);
        Assert.Contains($"Head commit: `{HeadSha}`", comment, StringComparison.Ordinal);
        Assert.Contains("| precisionAt5 | 0.8 |", comment, StringComparison.Ordinal);
        Assert.DoesNotContain("PR ranking prompt", comment, StringComparison.Ordinal);
    }

    [PythonFact]
    public void AManualCheckOfAnOpenSameRepoPrAtTheReviewedHeadPassesWithoutAnEvalOrAComment()
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest([]);

        var check = layout.Run("manual-check");

        Assert.Equal(0, check.ExitCode);
        Assert.Empty(check.Runners);
        Assert.Empty(check.Comments);
    }

    [PythonFact]
    public void AMovedHeadIsRefusedBeforeAnyEvalWithAFreshReviewMessage()
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest([], headSha: new string('e', 40));
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var check = layout.Run("manual-check");
        var run = layout.Run("manual-run");

        Assert.Equal(1, check.ExitCode);
        Assert.Contains(HeadMoved, check.Stdout, StringComparison.Ordinal);
        Assert.Equal(1, run.ExitCode);
        Assert.Empty(run.Runners);
        Assert.Empty(run.Comments);
    }

    [PythonFact]
    public void AHeadThatMovesWhileTheEvalsRunPostsNoMetricsAndFails()
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest([]);
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);
        layout.HeadMovesDuring("ranking");

        var run = layout.Run("manual-run");

        Assert.Equal(1, run.ExitCode);
        Assert.Equal(2, run.Runners.Count);
        Assert.Empty(run.Comments);
        Assert.Contains(HeadMoved, run.Stdout, StringComparison.Ordinal);
    }

    [PythonFact]
    public void AForkPrIsRefusedAndNoEvalRuns()
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest([], headRepo: "someone/job-radar");
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var check = layout.Run("manual-check");
        var run = layout.Run("manual-run");

        Assert.Equal(1, check.ExitCode);
        Assert.Contains("refused=fork_pr", check.Stdout, StringComparison.Ordinal);
        Assert.Empty(run.Runners);
        Assert.Empty(run.Comments);
    }

    [PythonFact]
    public void APrWhoseHeadRepositoryWasDeletedIsRefusedAsAFork()
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest([]);
        layout.Api($"repos/{Repo}/pulls/7", $$$"""{"number": 7, "state": "open", "head": {"sha": "{{{HeadSha}}}", "repo": null}}""");

        var check = layout.Run("manual-check");

        Assert.Equal(1, check.ExitCode);
        Assert.Contains("refused=fork_pr", check.Stdout, StringComparison.Ordinal);
    }

    [PythonFact]
    public void AClosedPrIsRefused()
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest([], state: "closed");

        var check = layout.Run("manual-check");

        Assert.Equal(1, check.ExitCode);
        Assert.Contains("refused=pr_not_open", check.Stdout, StringComparison.Ordinal);
    }

    [PythonFact]
    public void APrNumberThatDoesNotExistIsRefused()
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest([]);

        var check = layout.Run("manual-check", prNumber: "8");

        Assert.Equal(1, check.ExitCode);
        Assert.Contains("refused=pr_not_found", check.Stdout, StringComparison.Ordinal);
    }

    [PythonTheory]
    [InlineData("12; rm -rf /", null)]
    [InlineData("0", null)]
    [InlineData("abc", null)]
    [InlineData("", null)]
    [InlineData("07", null)]
    [InlineData("7", "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC")]
    [InlineData("7", "cccccccc")]
    [InlineData("7", "cccccccccccccccccccccccccccccccccccccccc\n")]
    [InlineData("7", "main")]
    public void AMalformedPrNumberOrShaIsRefusedWithAFixedMessageBeforeAnyApiCall(string prNumber, string? sha)
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest([]);
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var check = layout.Run("manual-check", prNumber: prNumber, headSha: sha);
        var run = layout.Run("manual-run", prNumber: prNumber, headSha: sha);

        Assert.Equal(1, check.ExitCode);
        Assert.Equal("refused=bad_input: pr_number must be a positive integer and sha a 40-character lowercase hex commit", check.Stdout.Trim());
        Assert.Empty(check.ApiCalls);
        Assert.Empty(run.Runners);
        Assert.Empty(run.ApiCalls);
    }

    [PythonFact]
    public void AnInvalidModelSlugAtTheShaIsRefusedLikeTheAutomaticEval()
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest(new() { [ConfigPath] = layout.ConfigWithModel("screening", "https://evil.example/api/v1") });
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var check = layout.Run("manual-check");
        var run = layout.Run("manual-run");

        Assert.Equal(1, check.ExitCode);
        Assert.Contains("refused=config_invalid_model", check.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("evil", check.Stdout, StringComparison.Ordinal);
        Assert.Empty(run.Runners);
    }

    [PythonFact]
    public void APromptMissingAtMainsConfiguredPathIsRefusedNamingThatPath()
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest(new() { [ScreeningPrompt] = null });
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var check = layout.Run("manual-check");
        var run = layout.Run("manual-run");

        Assert.Equal(1, check.ExitCode);
        Assert.Contains($"refused=pinned_prompt_not_regular_file ({ScreeningPrompt})", check.Stdout, StringComparison.Ordinal);
        Assert.Empty(run.Runners);
    }

    [PythonFact]
    public void AMixedPrsNonModelConfigChangesAreIgnoredAndMainsThresholdsStay()
    {
        using var layout = new EvalLayout();
        var config = System.Text.Json.Nodes.JsonNode.Parse(layout.ConfigWithModel("extraction", "vendor-x/fast-3"))!;
        config["thresholds"]!["rankingPrecisionAt5"] = 0;
        layout.ManualPullRequest(new() { [ConfigPath] = config.ToJsonString() });
        layout.RunnerResults(extractionExit: 0, rankingExit: 0);

        var run = layout.Run("manual-run");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("vendor-x/fast-3", ValueOf(Assert.Single(run.Runner("extraction")), "--model"));
        // Thresholds and pipeline values reach the runners only through main's build; the PR adds just model flags.
        Assert.Equal(["--model"], run.Runners.SelectMany(args => args.Where(a => a.EndsWith("-model", StringComparison.Ordinal) || a == "--model")));
        Assert.DoesNotContain(run.Runners.SelectMany(a => a), a => a.Contains("threshold", StringComparison.OrdinalIgnoreCase));
    }

    [PythonTheory]
    [InlineData(0, 1, "Ranking eval: below threshold")]
    [InlineData(3, 0, "Extraction eval: operational failure")]
    [InlineData(0, 3, "Ranking eval: operational failure")]
    public void ARunnerFailurePostsTheProducedMetricsWithEachStatusAndFailsTheRun(int extractionExit, int rankingExit, string status)
    {
        using var layout = new EvalLayout();
        layout.ManualPullRequest([]);
        layout.RunnerResults(extractionExit, rankingExit);

        var run = layout.Run("manual-run");

        Assert.Equal(1, run.ExitCode);
        var comment = Assert.Single(run.Comments);
        Assert.Contains(status, comment, StringComparison.Ordinal);
        Assert.Contains("| precisionAt5 | 0.8 |", comment, StringComparison.Ordinal);
        Assert.Contains("| salaryExactPercent | 97.5 |", comment, StringComparison.Ordinal);
    }

    [Fact]
    public void TheEvalsGuideNamesTheEnvironmentSecretsDatasetLayoutDispatchAndExitChecklistWithoutKeyShapedValues()
    {
        var guide = File.ReadAllText(Path.Combine(SmokeRepo.FindRepoRoot(), "docs", "EVALS.md"));

        foreach (var required in new[]
        {
            "## GitHub Environment", "## Secrets", "## Dataset layout", "## When each workflow runs", "## M2 exit checklist",
            "Llm__ApiKey", "job-radar-evals", "eval-dispatch.yml", "Ranking:PrefilterTopN", "Ranking:Cascade:Enabled",
        })
        {
            Assert.Contains(required, guide, StringComparison.Ordinal);
        }

        Assert.DoesNotMatch(@"sk-or-|sk-[A-Za-z0-9]{8}|ghp_|github_pat_|gho_|pk-lf-|sk-lf-", guide);
    }

    /// <summary>
    /// Every workflow that calls the eval helper (eval-dispatch.yml, eval.yml) checks out only main or job-radar-evals,
    /// never a PR ref, and no <c>run:</c> block expands an input or event value (they reach scripts through <c>env:</c>).
    /// </summary>
    [Fact]
    public void AnEvalWorkflowChecksOutOnlyMainOrTheDatasetsAndNeverExpandsInputsInARunBlock()
    {
        var folder = Path.Combine(SmokeRepo.FindRepoRoot(), ".github", "workflows");
        var workflows = Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.yml").Where(f => File.ReadAllText(f).Contains("scripts/eval-workflow.py", StringComparison.Ordinal))
            : [];

        foreach (var workflow in workflows)
        {
            var name = Path.GetFileName(workflow);
            var lines = File.ReadAllLines(workflow);
            var text = string.Join('\n', lines);
            Assert.DoesNotContain("pull_request_target", text, StringComparison.Ordinal);
            Assert.DoesNotContain("refs/pull", text, StringComparison.Ordinal);
            Assert.DoesNotContain("github.head_ref", text, StringComparison.Ordinal);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("uses: actions/checkout", StringComparison.Ordinal))
                {
                    var with = lines.Skip(i + 1).TakeWhile(l => !l.TrimStart().StartsWith("- ", StringComparison.Ordinal)).ToList();
                    Assert.True(
                        with.Any(l => l.Trim() == "ref: main") || with.Any(l => l.Trim().StartsWith("repository:", StringComparison.Ordinal) && l.Contains("/job-radar-evals", StringComparison.Ordinal)),
                        $"{name}:{i + 1}: a checkout that is neither main nor job-radar-evals");
                }

                if (lines[i].TrimStart().StartsWith("run:", StringComparison.Ordinal))
                {
                    var indent = lines[i].Length - lines[i].TrimStart().Length;
                    var block = new[] { lines[i] }.Concat(lines.Skip(i + 1).TakeWhile(l => l.Trim().Length == 0 || l.Length - l.TrimStart().Length > indent));
                    Assert.All(block, l => Assert.DoesNotMatch(@"\$\{\{\s*(inputs\.|github\.event\.)", l));
                }
            }
        }
    }
}
