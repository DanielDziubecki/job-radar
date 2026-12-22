using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Digest;
using JobRadar.Core.Extraction;
using JobRadar.Core.Ranking;
using JobRadar.Worker.Evals;

namespace JobRadar.Worker.Tests.Evals;

/// <summary>
/// The tracked <c>Evals/eval-config.json</c> (#119 AC11): four concrete model pins, pipeline settings inside the
/// existing validators' ranges, prompt files equal to the shipped system prompts, and no embeddings prompt or property
/// named like a secret; plus the ranking eval's prefilter, cascade and threshold pins (#121).
/// </summary>
public sealed class EvalConfigTests
{
    [Fact]
    public void TheTrackedConfigPinsFourConcreteModelsAndPipelineSettingsWithinTheValidatorsRanges()
    {
        var config = EvalConfig.Load();

        Assert.True(ModelSlug.IsValid(config.Models.Extraction, allowPreset: false));
        Assert.True(ModelSlug.IsValid(config.Models.Screening, allowPreset: false));
        Assert.True(ModelSlug.IsValid(config.Models.Ranking, allowPreset: false));
        Assert.True(ModelSlug.IsValid(config.Models.Embeddings, allowPreset: false));
        Assert.InRange(config.Pipeline.ExtractionMaxAttempts, ExtractionOptions.MinMaxAttempts, ExtractionOptions.MaxMaxAttempts);
        Assert.InRange(config.Pipeline.RankingMaxAttempts, RankingOptions.MinMaxAttempts, RankingOptions.MaxMaxAttempts);
        Assert.InRange(config.Pipeline.DigestMaxOffers, DigestOptions.MinMaxOffers, DigestOptions.MaxMaxOffers);

        // The pipeline values are explicitly set in the tracked file, not left to code defaults.
        using var document = JsonDocument.Parse(File.ReadAllText(TrackedConfigPath()));
        var pipeline = document.RootElement.GetProperty("pipeline");
        Assert.True(pipeline.GetProperty("extraction").TryGetProperty("maxAttempts", out _));
        Assert.True(pipeline.GetProperty("ranking").TryGetProperty("maxAttempts", out _));
        Assert.True(pipeline.GetProperty("digest").TryGetProperty("maxOffers", out _));
    }

    [Fact]
    public void TheTrackedExtractionAndRankingPromptFilesEqualTheShippedSystemPrompts()
    {
        var config = EvalConfig.Load();
        var root = RepoRoot();

        Assert.Equal(ExtractionJob.SystemPrompt, File.ReadAllText(Path.Combine(root, config.Prompts.Extraction)));
        Assert.Equal(RankingJob.SystemPrompt, File.ReadAllText(Path.Combine(root, config.Prompts.Ranking)));
    }

    [Fact]
    public void TheTrackedScreeningPromptFileEqualsTheShippedScreeningPrompt()
    {
        var config = EvalConfig.Load();

        Assert.Equal(OfferScreen.SystemPrompt, File.ReadAllText(Path.Combine(RepoRoot(), config.Prompts.Screening)));
    }

    [Fact]
    public void TheTrackedConfigRunsThePrefilterAndTheCascadeAndGatesRankingAt60Percent()
    {
        var config = EvalConfig.Load();

        Assert.InRange(config.Pipeline.PrefilterTopN, EvalConfig.MinPrefilterTopN, EvalConfig.MaxPrefilterTopN);
        Assert.True(config.Pipeline.CascadeEnabled);
        Assert.Equal(0.6m, config.Thresholds.RankingPrecisionAt5);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(EvalConfig.MaxPrefilterTopN + 1)]
    public void APrefilterTopNOutsideTheRangeIsRefused(int topN)
    {
        var path = Variant(config => config["pipeline"]!["prefilter"] = new JsonObject { ["topN"] = topN });

        Assert.Throws<InvalidOperationException>(() => EvalConfig.Load(path));
    }

    [Theory]
    [InlineData("false")]
    [InlineData("\"true\"")]
    [InlineData("null")]
    public void ACascadeThatIsNotEnabledIsRefused(string enabled)
    {
        var path = Variant(config => config["pipeline"]!["cascade"] = new JsonObject { ["enabled"] = JsonNode.Parse(enabled) });

        Assert.Throws<InvalidOperationException>(() => EvalConfig.Load(path));
    }

    [Fact]
    public void AMissingOrNullScreeningPromptIsRefused()
    {
        var missing = Variant(config => config["prompts"]!.AsObject().Remove("screening"));
        var nulled = Variant(config => config["prompts"]!["screening"] = null);

        Assert.Throws<InvalidOperationException>(() => EvalConfig.Load(missing));
        Assert.Throws<InvalidOperationException>(() => EvalConfig.Load(nulled));
    }

    [Fact]
    public void AnAbsentRankingThresholdDefaultsTo60Percent()
    {
        var path = Variant(config => config.Remove("thresholds"));

        Assert.Equal(0.6m, EvalConfig.Load(path).Thresholds.RankingPrecisionAt5);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("1", 1)]
    [InlineData("0.75", 0.75)]
    public void ARankingThresholdFrom0To1IsRead(string value, double expected)
    {
        var path = Variant(config => config["thresholds"] = new JsonObject { ["rankingPrecisionAt5"] = JsonNode.Parse(value) });

        Assert.Equal((decimal)expected, EvalConfig.Load(path).Thresholds.RankingPrecisionAt5);
    }

    [Theory]
    [InlineData("-0.1")]
    [InlineData("1.01")]
    [InlineData("\"0.6\"")]
    public void ARankingThresholdOutside0To1IsRefused(string value)
    {
        var path = Variant(config => config["thresholds"] = new JsonObject { ["rankingPrecisionAt5"] = JsonNode.Parse(value) });

        Assert.Throws<InvalidOperationException>(() => EvalConfig.Load(path));
    }

    // ---- #247 AC11: the criteria-judge gate and sweep ------------------------------------------------------------

    [Fact]
    public void TheTrackedConfigGatesTheCriteriaJudgeAt90PercentAndSweepsFiveThresholds()
    {
        var config = EvalConfig.Load();

        Assert.Equal(0.9, config.CriteriaJudge.MinAccuracy);
        Assert.Equal([0.5, 0.6, 0.7, 0.8, 0.9], config.CriteriaJudge.SweepDropProbabilities);
    }

    [Fact]
    public void AnAbsentCriteriaJudgeObjectFallsBackToTheDefaultsAndLeavesTheOtherSectionsAsTheyAre()
    {
        var path = Variant(config => config.Remove("criteriaJudge"));

        var loaded = EvalConfig.Load(path);
        var tracked = EvalConfig.Load();
        Assert.Equal(EvalConfig.DefaultCriteriaJudgeMinAccuracy, loaded.CriteriaJudge.MinAccuracy);
        Assert.Equal(EvalConfig.DefaultSweepDropProbabilities, loaded.CriteriaJudge.SweepDropProbabilities);
        Assert.Equal(tracked.Models, loaded.Models);
        Assert.Equal(tracked.Pipeline, loaded.Pipeline);
        Assert.Equal(tracked.Prompts, loaded.Prompts);
        Assert.Equal(tracked.Thresholds, loaded.Thresholds);
    }

    [Theory]
    [InlineData("-0.1")]
    [InlineData("1.5")]
    [InlineData("\"0.9\"")]
    public void ACriteriaJudgeMinAccuracyOutside0To1IsRefused(string value)
    {
        var path = Variant(config => config["criteriaJudge"] = new JsonObject { ["minAccuracy"] = JsonNode.Parse(value) });

        Assert.Throws<InvalidOperationException>(() => EvalConfig.Load(path));
    }

    [Theory]
    [InlineData("[0.5, 1.2]")]
    [InlineData("[-0.5]")]
    [InlineData("0.5")]
    public void ASweepValueOutside0To1IsRefused(string value)
    {
        var path = Variant(config => config["criteriaJudge"] = new JsonObject { ["sweepDropProbabilities"] = JsonNode.Parse(value) });

        Assert.Throws<InvalidOperationException>(() => EvalConfig.Load(path));
    }

    // ---- #247 AC10: the private set stays private and is documented -------------------------------------------------

    [Fact]
    public void TheRepositoryHoldsNoCriteriaJudgeCaseFile()
    {
        var root = RepoRoot();
        var cases = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !path.Contains(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToList();

        Assert.Empty(cases);
    }

    [Fact]
    public void TheEvalsGuideDescribesTheCriteriaJudgeRun()
    {
        var guide = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "EVALS.md"));

        Assert.Contains("eval criteria-judge --dataset", guide, StringComparison.Ordinal);
        Assert.Contains("criteria-judge/", guide, StringComparison.Ordinal);
        Assert.Contains("refused=dataset_invalid", guide, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTrackedConfigHasNoEmbeddingsPromptAndNoPropertyNameLikeASecret()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(TrackedConfigPath()));

        Assert.False(document.RootElement.GetProperty("prompts").TryGetProperty("embeddings", out _));
        AssertNoSecretShapedPropertyName(document.RootElement);
    }

    [Theory]
    [InlineData("vendor-x/model-1")]
    [InlineData("a/b")]
    [InlineData("openai/gpt-4o-mini")]
    [InlineData("vendor/model:free")]
    [InlineData("@preset/name")]
    public void TheSlugValidatorAcceptsConcreteSlugsAndPresetsAsOverrides(string value)
    {
        Assert.True(ModelSlug.IsValid(value, allowPreset: true));
    }

    [Fact]
    public void TheSlugValidatorRefusesAPresetForATrackedPin()
    {
        Assert.False(ModelSlug.IsValid("@preset/name", allowPreset: false));
        Assert.True(ModelSlug.IsValid("vendor-x/model-1", allowPreset: false));
    }

    [Theory]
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
    public void TheSlugValidatorRefusesValuesOutsideTheAgreedGrammar(string value)
    {
        Assert.False(ModelSlug.IsValid(value, allowPreset: true));
        Assert.False(ModelSlug.IsValid(value, allowPreset: false));
    }

    [Fact]
    public void TheSlugValidatorAcceptsUpTo100CharactersAndRefusesMore()
    {
        var hundred = "vendor/" + new string('a', 93);
        Assert.Equal(100, hundred.Length);
        Assert.True(ModelSlug.IsValid(hundred, allowPreset: true));
        Assert.False(ModelSlug.IsValid(hundred + "a", allowPreset: true));
    }

    private static void AssertNoSecretShapedPropertyName(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Assert.DoesNotContain("key", property.Name, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("secret", property.Name, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("token", property.Name, StringComparison.OrdinalIgnoreCase);
                    AssertNoSecretShapedPropertyName(property.Value);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AssertNoSecretShapedPropertyName(item);
                }

                break;
        }
    }

    /// <summary>A temp copy of the tracked config with <paramref name="change"/> applied.</summary>
    private static string Variant(Action<JsonObject> change)
    {
        var config = JsonNode.Parse(File.ReadAllText(TrackedConfigPath()))!.AsObject();
        change(config);
        var path = Path.Combine(Path.GetTempPath(), "jobradar-eval-config-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, config.ToJsonString());
        return path;
    }

    private static string TrackedConfigPath() => Path.Combine(RepoRoot(), "src", "JobRadar.Worker", "Evals", "eval-config.json");

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "JobRadar.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }
}
