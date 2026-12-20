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

/// <summary>The pipeline settings the evals run with, inside the existing validators' ranges.</summary>
public sealed record EvalPipeline(int ExtractionMaxAttempts, int RankingMaxAttempts, int DigestMaxOffers);

/// <summary>The repo-relative prompt file pins; screening's slot stays null until its eval, embeddings has no prompt.</summary>
public sealed record EvalPrompts(string Extraction, string? Screening, string Ranking);

/// <summary>
/// Reads and validates the tracked, non-secret <c>Evals/eval-config.json</c>: every model a non-blank concrete slug,
/// the pipeline values inside the options validators' ranges, the extraction and ranking prompt paths present, and
/// the screening prompt slot null. Used by the extraction eval and, later, by the ranking eval and the CI eval workflow.
/// </summary>
public sealed class EvalConfig
{
    /// <summary>The config's path relative to the application directory (copied to output and publish).</summary>
    public const string RelativePath = "Evals/eval-config.json";

    private EvalConfig(EvalModels models, EvalPipeline pipeline, EvalPrompts prompts)
    {
        Models = models;
        Pipeline = pipeline;
        Prompts = prompts;
    }

    /// <summary>The pinned models per stage.</summary>
    public EvalModels Models { get; }

    /// <summary>The pinned pipeline settings.</summary>
    public EvalPipeline Pipeline { get; }

    /// <summary>The pinned repo-relative prompt files.</summary>
    public EvalPrompts Prompts { get; }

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
                RangeInt(pipeline.GetProperty("digest"), "maxOffers", DigestOptions.MinMaxOffers, DigestOptions.MaxMaxOffers)),
            new EvalPrompts(
                RequiredString(prompts, "extraction"),
                NullScreeningPrompt(prompts),
                RequiredString(prompts, "ranking")));
    }

    /// <summary>The screening prompt slot stays null until the screening eval; a pinned path is refused.</summary>
    private static string? NullScreeningPrompt(JsonElement prompts)
    {
        if (prompts.TryGetProperty("screening", out var property) && property.ValueKind != JsonValueKind.Null)
        {
            throw new InvalidOperationException("The eval config prompts.screening must stay null until the screening eval.");
        }

        return null;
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
