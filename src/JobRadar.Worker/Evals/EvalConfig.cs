using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.Core.Digest;
using JobRadar.Core.Extraction;
using JobRadar.Core.Ranking;

namespace JobRadar.Worker.Evals;

/// <summary>
/// The model slug grammar shared by <c>eval --model</c> and the tracked eval config: ASCII only, 3 to 100 characters,
/// <c>vendor/name</c> with an optional <c>:tag</c>, an optional leading <c>@</c> for OpenRouter presets, and no <c>..</c>
/// anywhere. Presets are accepted only as run-time overrides: a tracked baseline pin must be a concrete model ID,
/// because a preset can change behind a fixed name.
/// </summary>
public static partial class ModelSlug
{
    /// <summary>True when <paramref name="value"/> is a valid slug; presets need <paramref name="allowPreset"/>.</summary>
    public static bool IsValid(string? value, bool allowPreset)
    {
        if (value is null || value.Length is < 3 or > 100 || !value.All(char.IsAscii))
        {
            return false;
        }

        if (value.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (!allowPreset && value.StartsWith('@'))
        {
            return false;
        }

        return SlugPattern().IsMatch(value);
    }

    // \z, not $: a trailing newline must not pass.
    [GeneratedRegex(@"^@?[a-z0-9][a-z0-9._-]*/[a-z0-9][a-z0-9._-]*(:[a-z0-9][a-z0-9._-]*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();
}

/// <summary>The four concrete model pins of the tracked eval config.</summary>
public sealed record EvalModels(string Extraction, string Screening, string Ranking, string Embeddings);

/// <summary>
/// The pipeline settings the evals run with, inside the existing validators' ranges. The ranking eval always runs
/// the vector prefilter at <see cref="PrefilterTopN"/> and the screening cascade (<see cref="CascadeEnabled"/> is
/// always true), whatever appsettings says.
/// </summary>
public sealed record EvalPipeline(int ExtractionMaxAttempts, int RankingMaxAttempts, int DigestMaxOffers, int PrefilterTopN, bool CascadeEnabled);

/// <summary>The repo-relative prompt file pins; embeddings has no prompt.</summary>
public sealed record EvalPrompts(string Extraction, string Screening, string Ranking);

/// <summary>The eval gates; the ranking eval fails below <see cref="RankingPrecisionAt5"/> (0 to 1, default 0.6).</summary>
public sealed record EvalThresholds(decimal RankingPrecisionAt5);

/// <summary>
/// The <c>eval criteria-judge</c> gates: the run fails below <see cref="MinAccuracy"/> (0 to 1, default 0.9), and the
/// report lists the false drops at each of <see cref="SweepDropProbabilities"/> (each 0 to 1).
/// </summary>
public sealed record EvalCriteriaJudge(double MinAccuracy, IReadOnlyList<double> SweepDropProbabilities);

/// <summary>
/// Reads and validates the tracked, non-secret <c>Evals/eval-config.json</c>: every model a non-blank concrete slug,
/// the pipeline values inside the options validators' ranges, the prefilter top N from <see cref="MinPrefilterTopN"/>
/// to <see cref="MaxPrefilterTopN"/>, the cascade enabled, the extraction, screening and ranking prompt paths present,
/// and an optional ranking precision@5 threshold from 0 to 1. Used by the extraction and ranking evals and the CI eval
/// workflow. The threshold is tracked here and never a command-line flag, so a run cannot lower its own gate.
/// </summary>
public sealed class EvalConfig
{
    /// <summary>The config's path relative to the application directory (copied to output and publish).</summary>
    public const string RelativePath = "Evals/eval-config.json";

    /// <summary>
    /// The smallest prefilter top N: the ranking eval always runs the prefilter, and <c>Ranking:PrefilterTopN</c> 0
    /// turns it off (#116).
    /// </summary>
    public const int MinPrefilterTopN = 1;

    /// <summary>The largest prefilter top N the eval accepts.</summary>
    public const int MaxPrefilterTopN = 1000;

    /// <summary>The ranking precision@5 gate when the config sets none: the plan's quality bar.</summary>
    public const decimal DefaultRankingPrecisionAt5 = 0.6m;

    /// <summary>The criteria-judge accuracy gate when the config sets none.</summary>
    public const double DefaultCriteriaJudgeMinAccuracy = 0.9;

    /// <summary>The criteria-judge sweep thresholds when the config sets none.</summary>
    public static IReadOnlyList<double> DefaultSweepDropProbabilities { get; } = [0.5, 0.6, 0.7, 0.8, 0.9];

    private EvalConfig(EvalModels models, EvalPipeline pipeline, EvalPrompts prompts, EvalThresholds thresholds, EvalCriteriaJudge criteriaJudge)
    {
        CriteriaJudge = criteriaJudge;
        Models = models;
        Pipeline = pipeline;
        Prompts = prompts;
        Thresholds = thresholds;
    }

    /// <summary>The pinned models per stage.</summary>
    public EvalModels Models { get; }

    /// <summary>The pinned pipeline settings.</summary>
    public EvalPipeline Pipeline { get; }

    /// <summary>The pinned repo-relative prompt files.</summary>
    public EvalPrompts Prompts { get; }

    /// <summary>The eval gates.</summary>
    public EvalThresholds Thresholds { get; }

    /// <summary>The criteria-judge eval's gate and sweep thresholds.</summary>
    public EvalCriteriaJudge CriteriaJudge { get; }

    /// <summary>Loads the config copied next to the application.</summary>
    public static EvalConfig Load() => Load(Path.Combine(AppContext.BaseDirectory, "Evals", "eval-config.json"));

    /// <summary>Loads and validates the config at <paramref name="path"/>; an invalid one throws with a fixed message.</summary>
    public static EvalConfig Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"The eval config {RelativePath} is missing from the output.");
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var models = root.GetProperty("models");
        var pipeline = root.GetProperty("pipeline");
        var prompts = root.GetProperty("prompts");
        return new EvalConfig(
            new EvalModels(
                ConcreteModel(models, "extraction"),
                ConcreteModel(models, "screening"),
                ConcreteModel(models, "ranking"),
                ConcreteModel(models, "embeddings")),
            new EvalPipeline(
                RangeInt(pipeline.GetProperty("extraction"), "maxAttempts", ExtractionOptions.MinMaxAttempts, ExtractionOptions.MaxMaxAttempts),
                RangeInt(pipeline.GetProperty("ranking"), "maxAttempts", RankingOptions.MinMaxAttempts, RankingOptions.MaxMaxAttempts),
                RangeInt(pipeline.GetProperty("digest"), "maxOffers", DigestOptions.MinMaxOffers, DigestOptions.MaxMaxOffers),
                RangeInt(pipeline.GetProperty("prefilter"), "topN", MinPrefilterTopN, MaxPrefilterTopN),
                CascadeEnabled(pipeline)),
            new EvalPrompts(
                RequiredString(prompts, "extraction"),
                RequiredString(prompts, "screening"),
                RequiredString(prompts, "ranking")),
            new EvalThresholds(RankingThreshold(root)),
            CriteriaJudgeSettings(root));
    }

    /// <summary>The optional criteriaJudge object: minAccuracy and sweepDropProbabilities, each 0 to 1, with defaults.</summary>
    private static EvalCriteriaJudge CriteriaJudgeSettings(JsonElement root)
    {
        if (!root.TryGetProperty("criteriaJudge", out var section) || section.ValueKind == JsonValueKind.Null)
        {
            return new EvalCriteriaJudge(DefaultCriteriaJudgeMinAccuracy, DefaultSweepDropProbabilities);
        }

        if (section.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The eval config criteriaJudge must be an object.");
        }

        var minAccuracy = DefaultCriteriaJudgeMinAccuracy;
        if (section.TryGetProperty("minAccuracy", out var min) && min.ValueKind != JsonValueKind.Null)
        {
            minAccuracy = Probability(min, "criteriaJudge.minAccuracy");
        }

        var sweep = DefaultSweepDropProbabilities;
        if (section.TryGetProperty("sweepDropProbabilities", out var list) && list.ValueKind != JsonValueKind.Null)
        {
            if (list.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("The eval config criteriaJudge.sweepDropProbabilities must be a list.");
            }

            sweep = list.EnumerateArray().Select(item => Probability(item, "criteriaJudge.sweepDropProbabilities")).ToList();
        }

        return new EvalCriteriaJudge(minAccuracy, sweep);
    }

    private static double Probability(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value) && double.IsFinite(value) && value is >= 0 and <= 1
            ? value
            : throw new InvalidOperationException($"The eval config {name} must be from 0 to 1.");

    /// <summary>The ranking eval always screens: pipeline.cascade.enabled must be the literal true.</summary>
    private static bool CascadeEnabled(JsonElement pipeline)
    {
        if (!pipeline.TryGetProperty("cascade", out var cascade) || cascade.ValueKind != JsonValueKind.Object
            || !cascade.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True)
        {
            throw new InvalidOperationException("The eval config pipeline.cascade.enabled must be true.");
        }

        return true;
    }

    /// <summary>The optional thresholds.rankingPrecisionAt5, from 0 to 1; absent means the default 0.6.</summary>
    private static decimal RankingThreshold(JsonElement root)
    {
        if (!root.TryGetProperty("thresholds", out var thresholds) || thresholds.ValueKind == JsonValueKind.Null)
        {
            return DefaultRankingPrecisionAt5;
        }

        if (thresholds.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The eval config thresholds must be an object.");
        }

        if (!thresholds.TryGetProperty("rankingPrecisionAt5", out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return DefaultRankingPrecisionAt5;
        }

        if (property.ValueKind != JsonValueKind.Number || !property.TryGetDecimal(out var value) || value < 0m || value > 1m)
        {
            throw new InvalidOperationException("The eval config thresholds.rankingPrecisionAt5 must be from 0 to 1.");
        }

        return value;
    }

    private static string ConcreteModel(JsonElement models, string name)
    {
        var value = RequiredString(models, name);
        return ModelSlug.IsValid(value, allowPreset: false)
            ? value
            : throw new InvalidOperationException($"The eval config models.{name} is not a concrete model slug.");
    }

    private static string RequiredString(JsonElement element, string name)
    {
        var text = element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException($"The eval config is missing a non-blank {name} entry.");
        }

        return text;
    }

    private static int RangeInt(JsonElement element, string name, int min, int max)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number
            || !property.TryGetInt32(out var value) || value < min || value > max)
        {
            throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"The eval config {name} must be from {min} to {max}."));
        }

        return value;
    }
}
