using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Ranking;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Core.Cost;

/// <summary>The reason codes <see cref="CostProjection.Evaluate"/> gives when it can't approve.</summary>
public static class CostRejection
{
    /// <summary>A model is blank, a preset (<c>@…</c>), an <c>openrouter/…</c> router, or not a plain vendor/model slug.</summary>
    public const string UnpinnedModel = "unpinned_model";

    /// <summary>A model slug carries a <c>:variant</c>, which routes differently from the plain slug.</summary>
    public const string UnsupportedRoute = "unsupported_route";

    /// <summary>A model has no price entry.</summary>
    public const string MissingPrice = "missing_price";

    /// <summary>A price field is omitted, malformed or negative.</summary>
    public const string InvalidPrice = "invalid_price";

    /// <summary>A price entry's TokenBound is not <c>utf8-bytes</c>.</summary>
    public const string UnsupportedTokenBound = "unsupported_token_bound";

    /// <summary>A price entry's Coverage is missing or not <c>all-charges</c>.</summary>
    public const string UncoveredCharge = "uncovered_charge";

    /// <summary>One of the six <c>Llm:Limits</c> settings is unset, malformed or below 1.</summary>
    public const string InvalidLimit = "invalid_limit";

    /// <summary>A volume is missing, malformed or out of range.</summary>
    public const string InvalidVolume = "invalid_volume";

    /// <summary>Extraction or Ranking MaxAttempts is malformed or outside 1..5.</summary>
    public const string InvalidRetries = "invalid_retries";

    /// <summary><c>Llm:BaseUrl</c> is not the OpenRouter default.</summary>
    public const string UnsupportedEndpoint = "unsupported_endpoint";

    /// <summary>The projected monthly cost is above the budget.</summary>
    public const string OverBudget = "over_budget";
}

/// <summary>The projected worst case of one step: its requests a month and their cost in USD.</summary>
public sealed record CostStepProjection(string Step, long Requests, decimal Usd);

/// <summary>
/// The outcome of <see cref="CostProjection.Evaluate"/>. When <see cref="Reason"/> is null the settings are
/// approvable: <see cref="AssumptionsHash"/> identifies them and <see cref="MonthlyUsd"/> is at most the budget. Otherwise
/// <see cref="Reason"/> is one <see cref="CostRejection"/> code and <see cref="Setting"/> names at most the setting.
/// </summary>
public sealed record CostProjectionResult(
    string? Reason,
    string? Setting,
    IReadOnlyList<CostStepProjection> Steps,
    decimal MonthlyUsd,
    string? AssumptionsHash)
{
    /// <summary>Whether the settings can be approved.</summary>
    public bool Approved => Reason is null;

    /// <summary>Whether the projection is above <see cref="CostProjection.WarningShare"/> of the budget.</summary>
    public bool Warning => MonthlyUsd > CostProjection.MonthlyBudgetUsd * CostProjection.WarningShare;

    /// <summary>The projection's share of the monthly budget (1 = the whole budget).</summary>
    public decimal BudgetShare => MonthlyUsd / CostProjection.MonthlyBudgetUsd;

    internal static CostProjectionResult Reject(string reason, string? setting) => new(reason, setting, [], 0m, null);
}

/// <summary>
/// The worst-case monthly LLM bill of the deployed settings, with no live lookup (D5, Daniel's decisions on #70). Only
/// pinned <c>vendor/model</c> slugs on the OpenRouter default endpoint are accepted. Each step is priced at its model's
/// declared highest rates (<c>CostProjection:Prices</c>), which must state <c>TokenBound = utf8-bytes</c> (at most one
/// input token per byte plus <c>RequestOverheadTokens</c> per request, at most <c>max_tokens</c> output) and
/// <c>Coverage = all-charges</c> (the rates and <c>RequestUsd</c> cover every charge on every route, failed attempts
/// included). Each chat attempt is priced at the enforced <c>Llm:Limits</c> in full, × MaxAttempts; rescoring after CV
/// replacements likewise; embeddings at <c>ceil(inputs / MaxBatchSize)</c> requests per snapshot attempt, each with
/// overhead and RequestUsd, × <see cref="DeduplicationJob.MaxSnapshotAttempts"/>. A month is 31 days.
/// </summary>
public static partial class CostProjection
{
    /// <summary>The monthly LLM budget in USD (D5).</summary>
    public const decimal MonthlyBudgetUsd = 30m;

    /// <summary>The share of the budget above which an approval carries a warning.</summary>
    public const decimal WarningShare = 0.8m;

    /// <summary>The days a projected month has.</summary>
    public const int DaysPerMonth = 31;

    /// <summary>The largest accepted volume value.</summary>
    public const long MaxVolume = 10_000_000;

    /// <summary>The configuration section.</summary>
    public const string SectionName = "CostProjection";

    /// <summary>The section of the price entries.</summary>
    public const string PricesSection = "CostProjection:Prices";

    /// <summary>The only accepted TokenBound.</summary>
    public const string Utf8BytesTokenBound = "utf8-bytes";

    /// <summary>The only accepted Coverage.</summary>
    public const string AllChargesCoverage = "all-charges";

    /// <summary>The step name of extraction in the breakdown.</summary>
    public const string ExtractionStep = "extraction";

    /// <summary>The step name of ranking in the breakdown.</summary>
    public const string RankingStep = "ranking";

    /// <summary>The step name of rescoring after CV replacements in the breakdown.</summary>
    public const string RescoringStep = "rescoring";

    /// <summary>The step name of embeddings in the breakdown.</summary>
    public const string EmbeddingsStep = "embeddings";

    /// <summary>The volume settings, each an upper bound on paid work with backlog and retries included.</summary>
    public static class Volumes
    {
        /// <summary>Raw offers sent to extraction per day (at least 1).</summary>
        public const string ExtractedOffersPerDay = "CostProjection:Volumes:ExtractedOffersPerDay";

        /// <summary>Canonical offers sent to ranking per day (at least 1).</summary>
        public const string RankedOffersPerDay = "CostProjection:Volumes:RankedOffersPerDay";

        /// <summary>Representatives embedded per snapshot attempt per day (at least 1).</summary>
        public const string EmbeddedInputsPerDay = "CostProjection:Volumes:EmbeddedInputsPerDay";

        /// <summary>CV replacements per month (0 or more).</summary>
        public const string CvReplacementsPerMonth = "CostProjection:Volumes:CvReplacementsPerMonth";

        /// <summary>Offers scored again after each CV replacement (0 or more).</summary>
        public const string OffersRescoredPerCvReplacement = "CostProjection:Volumes:OffersRescoredPerCvReplacement";
    }

    private const string ExtractionAttemptsSetting = ExtractionOptions.SectionName + ":" + nameof(ExtractionOptions.MaxAttempts);
    private const string RankingAttemptsSetting = RankingOptions.SectionName + ":" + nameof(RankingOptions.MaxAttempts);

    /// <summary>Validates the deployed settings in <paramref name="configuration"/> and projects their worst-case monthly cost.</summary>
    public static CostProjectionResult Evaluate(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        try
        {
            return EvaluateOrThrow(configuration);
        }
        catch (Rejected rejected)
        {
            return CostProjectionResult.Reject(rejected.Reason, rejected.Setting);
        }
    }

    private static CostProjectionResult EvaluateOrThrow(IConfiguration configuration)
    {
        var extractionModel = PinnedModel(configuration, LlmOptions.StepModelSetting(LlmSteps.Extraction));
        var rankingModel = PinnedModel(configuration, LlmOptions.StepModelSetting(LlmSteps.Ranking));
        var embeddingModel = PinnedModel(configuration, LlmOptions.EmbeddingModelSetting);

        var baseUrl = configuration[LlmOptions.BaseUrlSetting];
        if (new LlmOptions { BaseUrl = baseUrl }.ValidateBaseUrl(out var baseUri) is not null
            || baseUri is null
            || !string.Equals(baseUri.AbsoluteUri.TrimEnd('/'), LlmOptions.DefaultBaseUrl, StringComparison.Ordinal))
        {
            throw new Rejected(CostRejection.UnsupportedEndpoint, LlmOptions.BaseUrlSetting);
        }

        var limits = LlmLimits.AllSettings.ToDictionary(s => s, s => RequiredLimit(configuration, s), StringComparer.Ordinal);
        var extraction = new LlmChatLimits(
            limits[LlmLimits.MaxInputTokensSetting(LlmSteps.Extraction)], limits[LlmLimits.MaxOutputTokensSetting(LlmSteps.Extraction)]);
        var ranking = new LlmChatLimits(
            limits[LlmLimits.MaxInputTokensSetting(LlmSteps.Ranking)], limits[LlmLimits.MaxOutputTokensSetting(LlmSteps.Ranking)]);
        var embeddings = new LlmEmbeddingLimits(
            limits[LlmLimits.EmbeddingMaxInputTokensSetting], limits[LlmLimits.EmbeddingMaxBatchSizeSetting]);

        var extractionAttempts = Attempts(configuration, ExtractionAttemptsSetting, new ExtractionOptions().MaxAttempts, a =>
            new ExtractionOptionsValidator().Validate(null, new ExtractionOptions { MaxAttempts = a }).Succeeded);
        var rankingAttempts = Attempts(configuration, RankingAttemptsSetting, new RankingOptions().MaxAttempts, a =>
            new RankingOptionsValidator().Validate(null, new RankingOptions { MaxAttempts = a }).Succeeded);

        var extractedPerDay = Volume(configuration, Volumes.ExtractedOffersPerDay, minimum: 1);
        var rankedPerDay = Volume(configuration, Volumes.RankedOffersPerDay, minimum: 1);
        var embeddedPerDay = Volume(configuration, Volumes.EmbeddedInputsPerDay, minimum: 1);
        var cvReplacements = Volume(configuration, Volumes.CvReplacementsPerMonth, minimum: 0);
        var rescoredPerReplacement = Volume(configuration, Volumes.OffersRescoredPerCvReplacement, minimum: 0);

        var prices = Prices(configuration);
        var extractionPrice = PriceOf(prices, extractionModel, chat: true);
        var rankingPrice = PriceOf(prices, rankingModel, chat: true);
        var embeddingPrice = PriceOf(prices, embeddingModel, chat: false);

        List<CostStepProjection> steps;
        try
        {
            var extractionRequests = extractedPerDay * DaysPerMonth * extractionAttempts;
            var rankingRequests = rankedPerDay * DaysPerMonth * rankingAttempts;
            var rescoringRequests = cvReplacements * rescoredPerReplacement * rankingAttempts;
            var embeddingRequestsPerAttempt = (embeddedPerDay + embeddings.MaxBatchSize - 1) / embeddings.MaxBatchSize;
            var embeddingAttempts = (long)DeduplicationJob.MaxSnapshotAttempts * DaysPerMonth;
            var embeddingTokensPerAttempt = (embeddedPerDay * (decimal)embeddings.MaxInputTokens)
                + (embeddingRequestsPerAttempt * embeddingPrice.RequestOverheadTokens);
            var embeddingUsdPerAttempt = (embeddingTokensPerAttempt * embeddingPrice.InputUsdPerMillionTokens / 1_000_000m)
                + (embeddingRequestsPerAttempt * embeddingPrice.RequestUsd);
            steps =
            [
                new(ExtractionStep, extractionRequests, extractionRequests * ChatRequestUsd(extraction, extractionPrice)),
                new(RankingStep, rankingRequests, rankingRequests * ChatRequestUsd(ranking, rankingPrice)),
                new(RescoringStep, rescoringRequests, rescoringRequests * ChatRequestUsd(ranking, rankingPrice)),
                new(EmbeddingsStep, embeddingRequestsPerAttempt * embeddingAttempts, embeddingUsdPerAttempt * embeddingAttempts),
            ];
        }
        catch (OverflowException)
        {
            throw new Rejected(CostRejection.OverBudget, null);
        }

        decimal total;
        try
        {
            total = steps.Sum(s => s.Usd);
        }
        catch (OverflowException)
        {
            throw new Rejected(CostRejection.OverBudget, null);
        }

        if (total > MonthlyBudgetUsd)
        {
            return new CostProjectionResult(CostRejection.OverBudget, null, steps, total, null);
        }

        var hash = Hash(
            LlmOptions.DefaultBaseUrl,
            [(LlmSteps.Extraction, extractionModel), (LlmSteps.Ranking, rankingModel), (EmbeddingsStep, embeddingModel)],
            limits,
            [(ExtractionAttemptsSetting, extractionAttempts), (RankingAttemptsSetting, rankingAttempts)],
            [
                (Volumes.ExtractedOffersPerDay, extractedPerDay),
                (Volumes.RankedOffersPerDay, rankedPerDay),
                (Volumes.EmbeddedInputsPerDay, embeddedPerDay),
                (Volumes.CvReplacementsPerMonth, cvReplacements),
                (Volumes.OffersRescoredPerCvReplacement, rescoredPerReplacement),
            ],
            [extractionPrice, rankingPrice, embeddingPrice]);
        return new CostProjectionResult(null, null, steps, total, hash);
    }

    private static decimal ChatRequestUsd(LlmChatLimits limits, Price price) =>
        ((limits.MaxInputTokens + price.RequestOverheadTokens) * price.InputUsdPerMillionTokens / 1_000_000m)
        + (limits.MaxOutputTokens * price.OutputUsdPerMillionTokens / 1_000_000m)
        + price.RequestUsd;

    private static string PinnedModel(IConfiguration configuration, string setting)
    {
        var model = configuration[setting]?.Trim();
        if (string.IsNullOrEmpty(model) || model.StartsWith('@'))
        {
            throw new Rejected(CostRejection.UnpinnedModel, setting);
        }

        if (model.Contains(':', StringComparison.Ordinal))
        {
            throw new Rejected(CostRejection.UnsupportedRoute, setting);
        }

        if (!PinnedSlug().IsMatch(model) || model.StartsWith("openrouter/", StringComparison.Ordinal))
        {
            throw new Rejected(CostRejection.UnpinnedModel, setting);
        }

        return model;
    }

    private static int RequiredLimit(IConfiguration configuration, string setting)
    {
        try
        {
            return LlmOptions.ParseLimit(configuration[setting], setting) ?? throw new Rejected(CostRejection.InvalidLimit, setting);
        }
        catch (LlmNotConfiguredException)
        {
            throw new Rejected(CostRejection.InvalidLimit, setting);
        }
    }

    private static int Attempts(IConfiguration configuration, string setting, int fallback, Func<int, bool> valid)
    {
        // Only an absent setting takes the default; a blank one is a value the worker's binder can't use.
        var raw = configuration[setting];
        if (raw is null)
        {
            return fallback;
        }

        if (string.IsNullOrWhiteSpace(raw)
            || !int.TryParse(raw.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var attempts) || !valid(attempts))
        {
            throw new Rejected(CostRejection.InvalidRetries, setting);
        }

        return attempts;
    }

    private static long Volume(IConfiguration configuration, string setting, long minimum)
    {
        var raw = configuration[setting];
        if (string.IsNullOrWhiteSpace(raw)
            || !long.TryParse(raw.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            || value < minimum
            || value > MaxVolume)
        {
            throw new Rejected(CostRejection.InvalidVolume, setting);
        }

        return value;
    }

    /// <summary>
    /// Every price entry by model, each field read from configuration exactly once into an immutable snapshot, so the
    /// projection and the hash use the same declarations even if configuration reloads meanwhile. An entry without a
    /// Model is incomplete and gives invalid_price: dropping it could leave a lower declaration in force.
    /// </summary>
    private static Dictionary<string, List<RawPrice>> Prices(IConfiguration configuration)
    {
        var byModel = new Dictionary<string, List<RawPrice>>(StringComparer.Ordinal);
        foreach (var entry in configuration.GetSection(PricesSection).GetChildren())
        {
            var raw = new RawPrice(
                entry.Path,
                entry[nameof(RawPrice.Model)],
                entry[nameof(RawPrice.InputUsdPerMillionTokens)],
                entry[nameof(RawPrice.OutputUsdPerMillionTokens)],
                entry[nameof(RawPrice.RequestOverheadTokens)],
                entry[nameof(RawPrice.RequestUsd)],
                entry[nameof(RawPrice.TokenBound)],
                entry[nameof(RawPrice.Coverage)]);
            var model = raw.Model?.Trim();
            if (string.IsNullOrEmpty(model))
            {
                throw new Rejected(CostRejection.InvalidPrice, $"{entry.Path}:{nameof(RawPrice.Model)}");
            }

            if (!byModel.TryGetValue(model, out var list))
            {
                byModel[model] = list = [];
            }

            list.Add(raw);
        }

        return byModel;
    }

    /// <summary>
    /// Validates every declaration of <paramref name="model"/> and returns the price the projection uses: the highest
    /// value of each field, together with the validated declarations themselves, which the hash records.
    /// </summary>
    private static Price PriceOf(Dictionary<string, List<RawPrice>> prices, string model, bool chat)
    {
        if (!prices.TryGetValue(model, out var entries))
        {
            throw new Rejected(CostRejection.MissingPrice, PricesSection);
        }

        var declarations = new List<PriceDeclaration>(entries.Count);
        foreach (var entry in entries)
        {
            var declaration = new PriceDeclaration(
                Amount(entry.InputUsdPerMillionTokens, entry.Path, nameof(RawPrice.InputUsdPerMillionTokens), required: true),
                Amount(entry.OutputUsdPerMillionTokens, entry.Path, nameof(RawPrice.OutputUsdPerMillionTokens), required: chat),
                Amount(entry.RequestOverheadTokens, entry.Path, nameof(RawPrice.RequestOverheadTokens), required: true),
                Amount(entry.RequestUsd, entry.Path, nameof(RawPrice.RequestUsd), required: true));
            var tokenBound = entry.TokenBound?.Trim();
            if (string.IsNullOrEmpty(tokenBound))
            {
                throw new Rejected(CostRejection.InvalidPrice, $"{entry.Path}:{nameof(RawPrice.TokenBound)}");
            }

            if (!string.Equals(tokenBound, Utf8BytesTokenBound, StringComparison.Ordinal))
            {
                throw new Rejected(CostRejection.UnsupportedTokenBound, $"{entry.Path}:{nameof(RawPrice.TokenBound)}");
            }

            if (!string.Equals(entry.Coverage?.Trim(), AllChargesCoverage, StringComparison.Ordinal))
            {
                throw new Rejected(CostRejection.UncoveredCharge, $"{entry.Path}:{nameof(RawPrice.Coverage)}");
            }

            declarations.Add(declaration);
        }

        return new Price(
            model,
            declarations.Max(d => d.InputUsdPerMillionTokens ?? 0m),
            declarations.Max(d => d.OutputUsdPerMillionTokens ?? 0m),
            declarations.Max(d => d.RequestOverheadTokens ?? 0m),
            declarations.Max(d => d.RequestUsd ?? 0m),
            declarations);
    }

    /// <summary>
    /// A finite invariant decimal of at least 0 that a <see cref="decimal"/> holds exactly: digits with an optional
    /// fraction and exponent, and no sign other than <c>+</c>. A minus sign is refused outright, even on a value that
    /// would round to zero (<c>-0</c>, <c>-1e-29</c>), and so are NaN, infinities and values that would be rounded
    /// (more than 28 significant digits, a non-zero value below 1e-28) or overflow, so no declaration can turn into
    /// another number than the one written. An omitted field is invalid when required and null otherwise.
    /// </summary>
    private static decimal? Amount(string? raw, string path, string field, bool required)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return required ? throw new Rejected(CostRejection.InvalidPrice, $"{path}:{field}") : null;
        }

        return ExactNonNegativeDecimal(raw.Trim()) ?? throw new Rejected(CostRejection.InvalidPrice, $"{path}:{field}");
    }

    private const int MaxDecimalDigits = 28;

    private static decimal? ExactNonNegativeDecimal(string text)
    {
        var match = DecimalLiteral().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var integer = match.Groups["int"].Value;
        var fraction = match.Groups["frac"].Value;
        var exponent = match.Groups["exp"].Success
            ? int.Parse(match.Groups["exp"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
            : 0;
        var digits = (integer + fraction).TrimStart('0');
        if (digits.Length == 0)
        {
            return 0m;
        }

        // value = digits × 10^scaleExponent, with no trailing zeros in digits.
        var scaleExponent = (long)exponent - fraction.Length;
        var significant = digits.TrimEnd('0');
        scaleExponent += digits.Length - significant.Length;
        if (significant.Length > MaxDecimalDigits
            || scaleExponent < -MaxDecimalDigits
            || significant.Length + scaleExponent > MaxDecimalDigits)
        {
            return null;
        }

        var plain = scaleExponent >= 0
            ? significant + new string('0', (int)scaleExponent)
            : FractionText(significant, (int)-scaleExponent);
        return decimal.Parse(plain, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
    }

    private static string FractionText(string significant, int scale) =>
        significant.Length > scale
            ? significant[..^scale] + "." + significant[^scale..]
            : "0." + new string('0', scale - significant.Length) + significant;

    private static string Hash(
        string baseUrl,
        IEnumerable<(string Key, string Model)> models,
        Dictionary<string, int> limits,
        IEnumerable<(string Key, int Value)> attempts,
        IEnumerable<(string Key, long Value)> volumes,
        IEnumerable<Price> prices)
    {
        var lines = new List<string>
        {
            "format=2",
            $"base_url={baseUrl}",
            $"constant.budget_usd={Normalized(MonthlyBudgetUsd)}",
            $"constant.days_per_month={DaysPerMonth.ToString(CultureInfo.InvariantCulture)}",
            $"constant.max_snapshot_attempts={DeduplicationJob.MaxSnapshotAttempts.ToString(CultureInfo.InvariantCulture)}",
        };
        lines.AddRange(models.Select(m => $"model.{m.Key}={m.Model}"));
        lines.AddRange(limits.OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => $"limit.{l.Key}={l.Value.ToString(CultureInfo.InvariantCulture)}"));
        lines.AddRange(attempts.Select(a => $"attempts.{a.Key}={a.Value.ToString(CultureInfo.InvariantCulture)}"));
        lines.AddRange(volumes.Select(v => $"volume.{v.Key}={v.Value.ToString(CultureInfo.InvariantCulture)}"));
        // Every validated declaration of every priced model, the same values the projection took its maxima from (not
        // only those maxima), so a change to any of them (a lower duplicate entry included) gives another hash. TokenBound
        // and Coverage have one accepted value each, so they are recorded as those. Entries are canonicalized and sorted,
        // so their order in configuration doesn't matter.
        foreach (var price in prices.DistinctBy(p => p.Model, StringComparer.Ordinal).OrderBy(p => p.Model, StringComparer.Ordinal))
        {
            var declarations = price.Declarations
                .Select(d => string.Join(
                    ';',
                    $"input={Canonical(d.InputUsdPerMillionTokens)}",
                    $"output={Canonical(d.OutputUsdPerMillionTokens)}",
                    $"overhead={Canonical(d.RequestOverheadTokens)}",
                    $"request_usd={Canonical(d.RequestUsd)}",
                    $"token_bound={Utf8BytesTokenBound}",
                    $"coverage={AllChargesCoverage}"))
                .Order(StringComparer.Ordinal);
            lines.AddRange(declarations.Select(d => $"price.{price.Model}={d}"));
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    /// <summary>A validated price field as hashed: its normalized value, or <c>-</c> when omitted (only an optional output rate).</summary>
    private static string Canonical(decimal? value) => value is { } amount ? Normalized(amount) : "-";

    /// <summary>The value without trailing zeros, so 1.50 and 1.5 hash alike.</summary>
    private static string Normalized(decimal value) =>
        (value / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*/[a-z0-9][a-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PinnedSlug();

    [GeneratedRegex(@"^\+?(?<int>[0-9]+)(?:\.(?<frac>[0-9]+))?(?:[eE](?<exp>[+-]?[0-9]{1,4}))?$", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalLiteral();

    /// <summary>One price entry's fields as read from configuration, once.</summary>
    private sealed record RawPrice(
        string Path,
        string? Model,
        string? InputUsdPerMillionTokens,
        string? OutputUsdPerMillionTokens,
        string? RequestOverheadTokens,
        string? RequestUsd,
        string? TokenBound,
        string? Coverage);

    /// <summary>One validated price entry; an omitted optional output rate is null.</summary>
    private sealed record PriceDeclaration(
        decimal? InputUsdPerMillionTokens,
        decimal? OutputUsdPerMillionTokens,
        decimal? RequestOverheadTokens,
        decimal? RequestUsd);

    /// <summary>A model's price: the highest value of each field over its validated declarations, which it keeps for the hash.</summary>
    private sealed record Price(
        string Model,
        decimal InputUsdPerMillionTokens,
        decimal OutputUsdPerMillionTokens,
        decimal RequestOverheadTokens,
        decimal RequestUsd,
        IReadOnlyList<PriceDeclaration> Declarations);

    private sealed class Rejected(string reason, string? setting) : Exception(reason)
    {
        public string Reason { get; } = reason;

        public string? Setting { get; } = setting;
    }
}
