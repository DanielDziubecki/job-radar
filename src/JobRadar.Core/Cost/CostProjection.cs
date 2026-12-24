using System.Globalization;
using System.Numerics;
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

    /// <summary>A price field is omitted, malformed or negative, or a token rate is zero.</summary>
    public const string InvalidPrice = "invalid_price";

    /// <summary>A price entry's TokenBound is not <c>utf8-bytes</c>.</summary>
    public const string UnsupportedTokenBound = "unsupported_token_bound";

    /// <summary>A price entry's Coverage is missing or not <c>all-charges</c>.</summary>
    public const string UncoveredCharge = "uncovered_charge";

    /// <summary>A required <c>Llm:Limits</c> setting is unset, malformed or below 1.</summary>
    public const string InvalidLimit = "invalid_limit";

    /// <summary><c>Ranking:Cascade:Enabled</c> is set but not a boolean.</summary>
    public const string InvalidCascade = "invalid_cascade";

    /// <summary><c>Ranking:PrefilterTopN</c> is set but not a whole number of at least 0.</summary>
    public const string InvalidPrefilter = "invalid_prefilter";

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
    /// <summary>The monthly tailoring allowance (initial attempts and retries), only on an approvable tailoring projection.</summary>
    public long? TailoringAttemptsPerMonth { get; internal init; }

    /// <summary>The monthly application helper submit allowance, only on an approvable projection with the helper on.</summary>
    public long? ApplicationHelperSubmitsPerMonth { get; internal init; }

    /// <summary>The monthly /ask question allowance, only on an approvable projection with the market block on.</summary>
    public long? MarketQuestionsPerMonth { get; internal init; }

    /// <summary>The monthly source-filter call allowance, only on an approvable projection with the source-filter block on.</summary>
    public long? SourceFilterCallsPerMonth { get; internal init; }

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
/// overhead and RequestUsd, × <see cref="DeduplicationJob.MaxSnapshotAttempts"/>. While <c>Ranking:Cascade:Enabled</c>
/// is true, screening adds one call per ranked and per rescored offer (never retried) at the screening model and
/// limits, and the flag, model and limits join the hash; the worst case assumes every offer falls through. While
/// <c>Ranking:PrefilterTopN</c> is above 0, a 'prefilter' step prices the profile and every due candidate before the
/// cut at the embedding model: 31 profile requests a day-month, 31 × ceil(RankedOffersPerDay / MaxBatchSize) offer
/// batch requests and CvReplacementsPerMonth × (1 + ceil(OffersRescoredPerCvReplacement / MaxBatchSize)) requests,
/// each input at the full embedding MaxInputTokens and each request with its overhead and RequestUsd, never retried;
/// the value joins the hash only while it is on. When tailoring is configured, its monthly attempt allowance (including
/// retries) is priced at the full chat limits, and its model, limits and allowance join the hash. While
/// <c>Llm:Steps:CriteriaJudge:Model</c> is nonblank, a 'criteria-judge' step prices <c>JudgedOffersPerDay</c> × 31
/// requests (one per judged offer, never retried) at the judge's full limits, and its model, limits and volume join the
/// hash. While <c>CostProjection:Volumes:ApplicationHelperSubmitsPerMonth</c> is set or
/// <c>Llm:Steps:ApplicationHelper:Model</c> is nonblank, an 'application-helper' step prices every allowed submit at the
/// helper's full limits (one call, never retried), and its model, limits and allowance join the hash. While
/// <c>CostProjection:Volumes:MarketQuestionsPerMonth</c> is set, each /ask question is priced at its worst case: one
/// full-limit call each of market-classify, market-filters, market-rerank and market-answer, plus a 'market-embedding'
/// request of one input at the full embedding MaxInputTokens with its overhead and RequestUsd; the four models, their
/// limits and the volume join the hash (the embedding model and limits are already in it). While
/// <c>CostProjection:Volumes:SourceFilterCallsPerMonth</c> is set, a 'source-filter' step prices every allowed call on
/// the source-filter step (a parse or one per-board call) at its full limits, never retried, and its model, limits and
/// volume join the hash. The always-on
/// 'board-setup' step prices <c>BoardSetupsPerMonth</c> (default 4, 0 allowed) setups, each at its full caps:
/// <c>Llm:Limits:BoardSetup:MaxCalls</c> requests (default 30) and <c>Llm:Limits:BoardSetup:MaxUsd</c> USD (default
/// 0.20), with no price entry; the volume and both caps join the hash. A month is 31 days.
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

    /// <summary>The step name of the cascade's cheap screening in the breakdown.</summary>
    public const string ScreeningStep = "screening";

    /// <summary>The step name of the vector prefilter's embeddings in the breakdown.</summary>
    public const string PrefilterStep = "prefilter";

    /// <summary>The step name of board setups (the setup calls and the test read's judge calls) in the breakdown.</summary>
    public const string BoardSetupStep = LlmSteps.BoardSetup;

    /// <summary>The setups priced a month when <see cref="Volumes.BoardSetupsPerMonth"/> is absent.</summary>
    public const long DefaultBoardSetupsPerMonth = 4;

    /// <summary>The step name of the criteria judge in the breakdown.</summary>
    public const string CriteriaJudgeStep = LlmSteps.CriteriaJudge;

    /// <summary>The step name of the application helper in the breakdown.</summary>
    public const string ApplicationHelperStep = LlmSteps.ApplicationHelper;

    /// <summary>The step name of the /ask query embedding in the breakdown.</summary>
    public const string MarketEmbeddingStep = "market-embedding";

    /// <summary>The step name of source-filter calls (parses and per-board calls) in the breakdown.</summary>
    public const string SourceFilterStep = LlmSteps.SourceFilter;

    /// <summary>The market question steps priced per /ask question, in breakdown order.</summary>
    public static IReadOnlyList<string> MarketQuestionSteps { get; } =
        [LlmSteps.MarketClassify, LlmSteps.MarketFilters, LlmSteps.MarketRerank, LlmSteps.MarketAnswer];

    /// <summary>The cascade switch: absent means off; a non-boolean value gives <see cref="CostRejection.InvalidCascade"/>.</summary>
    public const string CascadeSetting = RankingOptions.SectionName + ":Cascade:Enabled";

    /// <summary>The prefilter top-N: absent or 0 means off; a negative or non-integer value gives <see cref="CostRejection.InvalidPrefilter"/>.</summary>
    public const string PrefilterSetting = RankingOptions.SectionName + ":" + nameof(RankingOptions.PrefilterTopN);

    /// <summary>
    /// The volume settings, each an operator-declared upper bound on paid work with backlog and retries included. They
    /// bound the projection only: nothing at run time limits the work to them.
    /// </summary>
    public static class Volumes
    {
        /// <summary>Raw offers sent to extraction per day (at least 1).</summary>
        public const string ExtractedOffersPerDay = "CostProjection:Volumes:ExtractedOffersPerDay";

        /// <summary>
        /// Upper bound on the canonical offers due per day before the prefilter, backlog and offers later Cut
        /// included (at least 1); the ranking step prices every declared candidate (a fail-soft skip ranks them all)
        /// and the prefilter step separately prices the embeddings for the same pool. It counts candidates, not
        /// scoring slots: with <c>Ranking:PrefilterTopN</c> 3 and 10 offers due a day, declare 10, not 3.
        /// </summary>
        public const string RankedOffersPerDay = "CostProjection:Volumes:RankedOffersPerDay";

        /// <summary>Representatives embedded per snapshot attempt per day (at least 1).</summary>
        public const string EmbeddedInputsPerDay = "CostProjection:Volumes:EmbeddedInputsPerDay";

        /// <summary>CV replacements per month (0 or more).</summary>
        public const string CvReplacementsPerMonth = "CostProjection:Volumes:CvReplacementsPerMonth";

        /// <summary>
        /// Upper bound on the offers due again after each CV replacement, before the prefilter, backlog and offers later
        /// Cut included (0 or more). It counts candidates, not scoring slots: with <c>Ranking:PrefilterTopN</c> 3 and
        /// five offers due after a replacement, declare 5, not 3.
        /// </summary>
        public const string OffersRescoredPerCvReplacement = "CostProjection:Volumes:OffersRescoredPerCvReplacement";

        /// <summary>All potentially billable tailoring attempts per month, initial and retry attempts combined (at least 1 when configured).</summary>
        public const string TailoringAttemptsPerMonth = "CostProjection:Volumes:TailoringAttemptsPerMonth";

        /// <summary>Offers sent to the criteria judge per day, run-now included (at least 1 while the judge is configured).</summary>
        public const string JudgedOffersPerDay = "CostProjection:Volumes:JudgedOffersPerDay";

        /// <summary>Application helper submits per month, failed ones included (at least 1 when configured).</summary>
        public const string ApplicationHelperSubmitsPerMonth = "CostProjection:Volumes:ApplicationHelperSubmitsPerMonth";

        /// <summary>/ask market questions per month, failed ones included (at least 1 when set).</summary>
        public const string MarketQuestionsPerMonth = "CostProjection:Volumes:MarketQuestionsPerMonth";

        /// <summary>
        /// Model calls on the source-filter step per month, failed ones included (at least 1 when set): each Check filter or
        /// sentence check, and each per-board call (one per source a shared filter is applied to).
        /// </summary>
        public const string SourceFilterCallsPerMonth = "CostProjection:Volumes:SourceFilterCallsPerMonth";

        /// <summary>Boards set up (or set up again) on /sources per month (0 or more, default 4).</summary>
        public const string BoardSetupsPerMonth = "CostProjection:Volumes:BoardSetupsPerMonth";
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

    /// <summary>
    /// The upper bound in USD of one request of the chat <paramref name="step"/> (<see cref="LlmSteps.Extraction"/> or
    /// <see cref="LlmSteps.CriteriaJudge"/>) at its full limits, priced as <see cref="Evaluate"/> prices one attempt: the
    /// step's pinned model at its declared highest rates, input limit plus overhead, output limit and RequestUsd, rounded
    /// up. Extraction takes its effective limits (the defaults when unset); the judge its effective input limit and its
    /// configured output limit. Null when the model, a price entry or a limit is missing or invalid.
    /// </summary>
    public static decimal? RequestBoundUsd(IConfiguration configuration, string step)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        try
        {
            var model = PinnedModel(configuration, LlmOptions.StepModelSetting(step));
            var inputSetting = LlmLimits.MaxInputTokensSetting(step);
            var outputSetting = LlmLimits.MaxOutputTokensSetting(step);
            var limits = step == LlmSteps.CriteriaJudge
                ? new LlmChatLimits(OptionalLimit(configuration, inputSetting) ?? LlmLimits.CriteriaJudgeMaxInputBytes, RequiredLimit(configuration, outputSetting))
                : new LlmChatLimits(
                    OptionalLimit(configuration, inputSetting) ?? LlmLimits.Extraction.MaxInputTokens,
                    OptionalLimit(configuration, outputSetting) ?? LlmLimits.Extraction.MaxOutputTokens);
            var price = PriceOf(Prices(configuration), model, chat: true);
            return RoundedUp(ChatRequestUnits(limits, price));
        }
        catch (Rejected)
        {
            return null;
        }
        catch (OverflowException)
        {
            return null;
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

        // Absent means off; only an explicit boolean turns the cascade on. While it is off, the screening model and
        // limit settings are not read at all, so the steps and the hash stay exactly those of the four base steps.
        var cascadeRaw = configuration[CascadeSetting];
        var cascade = false;
        if (cascadeRaw is not null && !bool.TryParse(cascadeRaw.Trim(), out cascade))
        {
            throw new Rejected(CostRejection.InvalidCascade, CascadeSetting);
        }

        // Absent or 0 means off; only a whole number above 0 turns the prefilter on. While it is off the steps and
        // the hash stay exactly those of the base steps (and the cascade, when on).
        var prefilterRaw = configuration[PrefilterSetting];
        var prefilterTopN = 0;
        if (prefilterRaw is not null
            && (!int.TryParse(prefilterRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out prefilterTopN) || prefilterTopN < 0))
        {
            throw new Rejected(CostRejection.InvalidPrefilter, PrefilterSetting);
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

        // With the cascade on, the worst case assumes every offer falls through: one screening call per ranked and
        // per rescored offer, never retried, priced at the screening model and limits.
        var screeningModel = string.Empty;
        var screeningInputSetting = LlmLimits.MaxInputTokensSetting(LlmSteps.Screening);
        var screeningOutputSetting = LlmLimits.MaxOutputTokensSetting(LlmSteps.Screening);
        var screeningInput = 0;
        var screeningOutput = 0;
        long screeningRequests = 0;
        BigInteger screeningUnits = BigInteger.Zero;
        if (cascade)
        {
            screeningModel = PinnedModel(configuration, LlmOptions.StepModelSetting(LlmSteps.Screening));
            screeningInput = RequiredLimit(configuration, screeningInputSetting);
            screeningOutput = RequiredLimit(configuration, screeningOutputSetting);
            var screeningPrice = PriceOf(prices, screeningModel, chat: true);
            screeningRequests = (rankedPerDay * DaysPerMonth) + (cvReplacements * rescoredPerReplacement);
            screeningUnits = screeningRequests * ChatRequestUnits(new LlmChatLimits(screeningInput, screeningOutput), screeningPrice);
        }

        // With the prefilter on, every due candidate is embedded before the cut: one profile input a day plus every
        // ranked offer, and one profile plus every rescored offer per CV replacement, batched like deduplication's
        // embeddings, each input at the full embedding limit and each request with its overhead and RequestUsd.
        long prefilterRequests = 0;
        BigInteger prefilterUnits = BigInteger.Zero;
        if (prefilterTopN > 0)
        {
            var offerBatches = (rankedPerDay + embeddings.MaxBatchSize - 1) / embeddings.MaxBatchSize;
            var rescoreBatches = (rescoredPerReplacement + embeddings.MaxBatchSize - 1) / embeddings.MaxBatchSize;
            prefilterRequests = DaysPerMonth + (DaysPerMonth * offerBatches) + (cvReplacements * (1 + rescoreBatches));
            var prefilterInputs = (DaysPerMonth * (1 + rankedPerDay)) + (cvReplacements * (1 + rescoredPerReplacement));
            prefilterUnits = TokenUsd(
                (prefilterInputs * (BigInteger)embeddings.MaxInputTokens * OneToken) + (prefilterRequests * Tokens(embeddingPrice.RequestOverheadTokens)),
                embeddingPrice.InputUsdPerMillionTokens)
                + (prefilterRequests * Exact(embeddingPrice.RequestUsd));
        }

        // Every amount is summed exactly, in units of 1e-62 USD (a token count has at most 28 decimal places, a rate 28
        // more and is per million tokens), so no charge is rounded, up or down, before the budget comparison.
        var extractionRequests = extractedPerDay * DaysPerMonth * extractionAttempts;
        var rankingRequests = rankedPerDay * DaysPerMonth * rankingAttempts;
        var rescoringRequests = cvReplacements * rescoredPerReplacement * rankingAttempts;
        var embeddingRequestsPerAttempt = (embeddedPerDay + embeddings.MaxBatchSize - 1) / embeddings.MaxBatchSize;
        var embeddingAttempts = (long)DeduplicationJob.MaxSnapshotAttempts * DaysPerMonth;
        var embeddingUsdPerAttempt =
            TokenUsd(
                (embeddedPerDay * (BigInteger)embeddings.MaxInputTokens * OneToken) + (embeddingRequestsPerAttempt * Tokens(embeddingPrice.RequestOverheadTokens)),
                embeddingPrice.InputUsdPerMillionTokens)
            + (embeddingRequestsPerAttempt * Exact(embeddingPrice.RequestUsd));
        var exactSteps = new (string Step, long Requests, BigInteger Units)[]
        {
            (ExtractionStep, extractionRequests, extractionRequests * ChatRequestUnits(extraction, extractionPrice)),
            (RankingStep, rankingRequests, rankingRequests * ChatRequestUnits(ranking, rankingPrice)),
            (RescoringStep, rescoringRequests, rescoringRequests * ChatRequestUnits(ranking, rankingPrice)),
            (EmbeddingsStep, embeddingRequestsPerAttempt * embeddingAttempts, embeddingUsdPerAttempt * embeddingAttempts),
        };
        var allSteps = exactSteps.ToList();
        if (prefilterTopN > 0)
        {
            allSteps.Add((PrefilterStep, prefilterRequests, prefilterUnits));
        }

        if (cascade)
        {
            allSteps.Add((ScreeningStep, screeningRequests, screeningUnits));
        }

        var optionLines = new List<string>();
        long? tailoringAllowance = null;
        var tailoringModelSetting = LlmOptions.StepModelSetting(LlmSteps.Tailoring);
        var tailoringModelRaw = configuration[tailoringModelSetting];
        var tailoringVolumeRaw = configuration[Volumes.TailoringAttemptsPerMonth];
        if (!string.IsNullOrWhiteSpace(tailoringModelRaw) || tailoringVolumeRaw is not null)
        {
            var attempts = Volume(tailoringVolumeRaw, Volumes.TailoringAttemptsPerMonth, minimum: 1);
            var model = PinnedModel(tailoringModelRaw, tailoringModelSetting);
            var inputSetting = LlmLimits.MaxInputTokensSetting(LlmSteps.Tailoring);
            var outputSetting = LlmLimits.MaxOutputTokensSetting(LlmSteps.Tailoring);
            var input = RequiredLimit(configuration, inputSetting);
            var output = RequiredLimit(configuration, outputSetting);
            var price = PriceOf(prices, model, chat: true);

            allSteps.Add((LlmSteps.Tailoring, attempts, attempts * ChatRequestUnits(new LlmChatLimits(input, output), price)));
            tailoringAllowance = attempts;
            optionLines.AddRange([
                $"model.{LlmSteps.Tailoring}={model}",
                $"limit.{inputSetting}={input.ToString(CultureInfo.InvariantCulture)}",
                $"limit.{outputSetting}={output.ToString(CultureInfo.InvariantCulture)}",
                $"volume.{Volumes.TailoringAttemptsPerMonth}={attempts.ToString(CultureInfo.InvariantCulture)}",
            ]);
        }

        // The helper is on when its volume is set or its model is nonblank: one call per submit, never retried, at the
        // full limits. Its lines follow the tailoring lines, so a configuration without it keeps its hash.
        long? helperAllowance = null;
        var helperModelSetting = LlmOptions.StepModelSetting(LlmSteps.ApplicationHelper);
        var helperModelRaw = configuration[helperModelSetting];
        var helperVolumeRaw = configuration[Volumes.ApplicationHelperSubmitsPerMonth];
        if (!string.IsNullOrWhiteSpace(helperModelRaw) || helperVolumeRaw is not null)
        {
            var model = PinnedModel(helperModelRaw, helperModelSetting);
            var inputSetting = LlmLimits.MaxInputTokensSetting(LlmSteps.ApplicationHelper);
            var outputSetting = LlmLimits.MaxOutputTokensSetting(LlmSteps.ApplicationHelper);
            var input = RequiredLimit(configuration, inputSetting);
            var output = RequiredLimit(configuration, outputSetting);
            var submits = Volume(helperVolumeRaw, Volumes.ApplicationHelperSubmitsPerMonth, minimum: 1);
            var price = PriceOf(prices, model, chat: true);

            allSteps.Add((ApplicationHelperStep, submits, submits * ChatRequestUnits(new LlmChatLimits(input, output), price)));
            helperAllowance = submits;
            optionLines.AddRange([
                $"model.{LlmSteps.ApplicationHelper}={model}",
                $"limit.{inputSetting}={input.ToString(CultureInfo.InvariantCulture)}",
                $"limit.{outputSetting}={output.ToString(CultureInfo.InvariantCulture)}",
                $"volume.{Volumes.ApplicationHelperSubmitsPerMonth}={submits.ToString(CultureInfo.InvariantCulture)}",
            ]);
        }

        // Only a nonblank judge model turns the step on; stray judge limits or volume alone change nothing.
        var judgeLines = new List<string>();
        var judgeModelSetting = LlmOptions.StepModelSetting(LlmSteps.CriteriaJudge);
        var judgeModelRaw = configuration[judgeModelSetting];
        if (!string.IsNullOrWhiteSpace(judgeModelRaw))
        {
            var model = PinnedModel(judgeModelRaw, judgeModelSetting);
            var inputSetting = LlmLimits.MaxInputTokensSetting(LlmSteps.CriteriaJudge);
            var outputSetting = LlmLimits.MaxOutputTokensSetting(LlmSteps.CriteriaJudge);
            var input = RequiredLimit(configuration, inputSetting);
            var output = RequiredLimit(configuration, outputSetting);
            var judgedPerDay = Volume(configuration, Volumes.JudgedOffersPerDay, minimum: 1);
            var price = PriceOf(prices, model, chat: true);

            var requests = judgedPerDay * DaysPerMonth;
            allSteps.Add((CriteriaJudgeStep, requests, requests * ChatRequestUnits(new LlmChatLimits(input, output), price)));
            judgeLines.AddRange([
                $"model.{LlmSteps.CriteriaJudge}={model}",
                $"limit.{inputSetting}={input.ToString(CultureInfo.InvariantCulture)}",
                $"limit.{outputSetting}={output.ToString(CultureInfo.InvariantCulture)}",
                $"volume.{Volumes.JudgedOffersPerDay}={judgedPerDay.ToString(CultureInfo.InvariantCulture)}",
            ]);
        }

        // The market block is on only while its volume is set (blank included): one call per question at each of the four
        // steps' full limits, never retried, plus one query embedding request. Its lines follow the judge lines.
        var marketLines = new List<string>();
        long? marketAllowance = null;
        var marketVolumeRaw = configuration[Volumes.MarketQuestionsPerMonth];
        if (marketVolumeRaw is not null)
        {
            var questions = Volume(marketVolumeRaw, Volumes.MarketQuestionsPerMonth, minimum: 1);
            foreach (var step in MarketQuestionSteps)
            {
                var modelSetting = LlmOptions.StepModelSetting(step);
                var model = PinnedModel(configuration, modelSetting);
                var inputSetting = LlmLimits.MaxInputTokensSetting(step);
                var outputSetting = LlmLimits.MaxOutputTokensSetting(step);
                var input = RequiredLimit(configuration, inputSetting);
                var output = RequiredLimit(configuration, outputSetting);
                var price = PriceOf(prices, model, chat: true);

                allSteps.Add((step, questions, questions * ChatRequestUnits(new LlmChatLimits(input, output), price)));
                marketLines.AddRange([
                    $"model.{step}={model}",
                    $"limit.{inputSetting}={input.ToString(CultureInfo.InvariantCulture)}",
                    $"limit.{outputSetting}={output.ToString(CultureInfo.InvariantCulture)}",
                ]);
            }

            var queryEmbeddingUnits =
                TokenUsd((embeddings.MaxInputTokens * OneToken) + Tokens(embeddingPrice.RequestOverheadTokens), embeddingPrice.InputUsdPerMillionTokens)
                + Exact(embeddingPrice.RequestUsd);
            allSteps.Add((MarketEmbeddingStep, questions, questions * queryEmbeddingUnits));
            marketAllowance = questions;
            marketLines.Add($"volume.{Volumes.MarketQuestionsPerMonth}={questions.ToString(CultureInfo.InvariantCulture)}");
        }

        // The source-filter block is on only while its volume is set: every call (parse or per-board) at the full limits.
        var sourceFilterLines = new List<string>();
        long? sourceFilterAllowance = null;
        var sourceFilterVolumeRaw = configuration[Volumes.SourceFilterCallsPerMonth];
        if (sourceFilterVolumeRaw is not null)
        {
            var calls = Volume(sourceFilterVolumeRaw, Volumes.SourceFilterCallsPerMonth, minimum: 1);
            var model = PinnedModel(configuration, LlmOptions.StepModelSetting(LlmSteps.SourceFilter));
            var inputSetting = LlmLimits.MaxInputTokensSetting(LlmSteps.SourceFilter);
            var outputSetting = LlmLimits.MaxOutputTokensSetting(LlmSteps.SourceFilter);
            var input = RequiredLimit(configuration, inputSetting);
            var output = RequiredLimit(configuration, outputSetting);
            var price = PriceOf(prices, model, chat: true);

            allSteps.Add((SourceFilterStep, calls, calls * ChatRequestUnits(new LlmChatLimits(input, output), price)));
            sourceFilterAllowance = calls;
            sourceFilterLines.AddRange([
                $"model.{LlmSteps.SourceFilter}={model}",
                $"limit.{inputSetting}={input.ToString(CultureInfo.InvariantCulture)}",
                $"limit.{outputSetting}={output.ToString(CultureInfo.InvariantCulture)}",
                $"volume.{Volumes.SourceFilterCallsPerMonth}={calls.ToString(CultureInfo.InvariantCulture)}",
            ]);
        }

        // Every setup is priced at its full caps: MaxCalls requests and MaxUsd, whatever the models' prices.
        var boardSetupsRaw = configuration[Volumes.BoardSetupsPerMonth];
        var boardSetups = boardSetupsRaw is null ? DefaultBoardSetupsPerMonth : Volume(boardSetupsRaw, Volumes.BoardSetupsPerMonth, minimum: 0);
        var boardSetupCalls = OptionalLimit(configuration, LlmLimits.BoardSetupMaxCallsSetting) ?? LlmLimits.BoardSetupMaxCalls;
        var boardSetupUsd = OptionalUsd(configuration, LlmLimits.BoardSetupMaxUsdSetting) ?? LlmLimits.BoardSetupMaxUsd;
        allSteps.Add((BoardSetupStep, boardSetups * boardSetupCalls, boardSetups * Exact(boardSetupUsd)));

        var totalUnits = allSteps.Aggregate(BigInteger.Zero, (sum, step) => sum + step.Units);

        List<CostStepProjection> steps;
        decimal total;
        try
        {
            steps = allSteps.Select(s => new CostStepProjection(s.Step, s.Requests, RoundedUp(s.Units))).ToList();
            total = RoundedUp(totalUnits);
        }
        catch (OverflowException)
        {
            throw new Rejected(CostRejection.OverBudget, null);
        }

        if (totalUnits > Exact(MonthlyBudgetUsd))
        {
            return new CostProjectionResult(CostRejection.OverBudget, null, steps, total, null);
        }

        if (prefilterTopN > 0)
        {
            optionLines.Add($"prefilter.{PrefilterSetting}={prefilterTopN.ToString(CultureInfo.InvariantCulture)}");
        }

        if (cascade)
        {
            optionLines.AddRange([
                $"cascade.{CascadeSetting}=true",
                $"model.{LlmSteps.Screening}={screeningModel}",
                $"limit.{screeningInputSetting}={screeningInput.ToString(CultureInfo.InvariantCulture)}",
                $"limit.{screeningOutputSetting}={screeningOutput.ToString(CultureInfo.InvariantCulture)}",
            ]);
        }

        optionLines.AddRange(judgeLines);
        optionLines.AddRange(marketLines);
        optionLines.AddRange(sourceFilterLines);
        optionLines.AddRange([
            $"volume.{Volumes.BoardSetupsPerMonth}={boardSetups.ToString(CultureInfo.InvariantCulture)}",
            $"limit.{LlmLimits.BoardSetupMaxCallsSetting}={boardSetupCalls.ToString(CultureInfo.InvariantCulture)}",
            $"limit.{LlmLimits.BoardSetupMaxUsdSetting}={Normalized(boardSetupUsd)}",
        ]);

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
            prices,
            optionLines);
        return new CostProjectionResult(null, null, steps, total, hash)
        {
            TailoringAttemptsPerMonth = tailoringAllowance,
            ApplicationHelperSubmitsPerMonth = helperAllowance,
            MarketQuestionsPerMonth = marketAllowance,
            SourceFilterCallsPerMonth = sourceFilterAllowance,
        };
    }

    /// <summary>
    /// The decimal places of the exact USD unit: a token count with up to 28 decimal places (a fractional overhead) times
    /// a rate with up to 28, per million (6 more). Every product of the projection is a whole number of these units.
    /// </summary>
    private const int UnitScale = (2 * MaxDecimalDigits) + 6;

    /// <summary>One token in exact token units of 1e-28.</summary>
    private static readonly BigInteger OneToken = BigInteger.Pow(10, MaxDecimalDigits);

    /// <summary>One chat attempt at its full limits, in exact units.</summary>
    private static BigInteger ChatRequestUnits(LlmChatLimits limits, Price price) =>
        TokenUsd((limits.MaxInputTokens * OneToken) + Tokens(price.RequestOverheadTokens), price.InputUsdPerMillionTokens)
        + TokenUsd(limits.MaxOutputTokens * OneToken, price.OutputUsdPerMillionTokens)
        + Exact(price.RequestUsd);

    /// <summary>
    /// A token count in exact token units (so a declared fractional overhead counts in full) at
    /// <paramref name="usdPerMillion"/>, in exact USD units: token units of 1e-28 times rate units of 1e-28 USD per
    /// million tokens are units of 1e-62 USD, with no division and so no rounding.
    /// </summary>
    private static BigInteger TokenUsd(BigInteger tokenUnits, decimal usdPerMillion) => tokenUnits * Scaled(usdPerMillion, MaxDecimalDigits);

    /// <summary>A USD amount in exact units of 1e-62.</summary>
    private static BigInteger Exact(decimal value) => Scaled(value, UnitScale);

    /// <summary>A token count in exact units of 1e-28.</summary>
    private static BigInteger Tokens(decimal value) => Scaled(value, MaxDecimalDigits);

    /// <summary>A decimal as a whole number of units of 10^-<paramref name="unitScale"/> (at least 28, so exact).</summary>
    private static BigInteger Scaled(decimal value, int unitScale)
    {
        var bits = decimal.GetBits(value);
        var mantissa = (new BigInteger((uint)bits[2]) << 64) | (new BigInteger((uint)bits[1]) << 32) | new BigInteger((uint)bits[0]);
        var scale = (bits[3] >> 16) & 0xFF;
        var units = mantissa * BigInteger.Pow(10, unitScale - scale);
        return value < 0 ? -units : units;
    }

    /// <summary>
    /// Exact units as the nearest decimal at or above them: exact when a decimal can hold the value, otherwise rounded up
    /// at the finest scale that fits, so a reported amount is never below the charge and compares with any whole-cent
    /// threshold as the exact value does. Throws <see cref="OverflowException"/> beyond the decimal range.
    /// </summary>
    private static decimal RoundedUp(BigInteger units)
    {
        var maxMantissa = (BigInteger.One << 96) - 1;
        for (var scale = MaxDecimalDigits; scale >= 0; scale--)
        {
            var divisor = BigInteger.Pow(10, UnitScale - scale);
            var mantissa = BigInteger.DivRem(units, divisor, out var remainder);
            if (!remainder.IsZero)
            {
                mantissa += 1;
            }

            if (mantissa <= maxMantissa)
            {
                var bytes = mantissa.ToByteArray(isUnsigned: true, isBigEndian: false);
                Array.Resize(ref bytes, 12);
                return new decimal(BitConverter.ToInt32(bytes, 0), BitConverter.ToInt32(bytes, 4), BitConverter.ToInt32(bytes, 8), false, (byte)scale);
            }
        }

        throw new OverflowException();
    }

    private static string PinnedModel(IConfiguration configuration, string setting) => PinnedModel(configuration[setting], setting);

    private static string PinnedModel(string? raw, string setting)
    {
        var model = raw?.Trim();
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

    private static int? OptionalLimit(IConfiguration configuration, string setting)
    {
        try
        {
            return LlmOptions.ParseLimit(configuration[setting], setting);
        }
        catch (LlmNotConfiguredException)
        {
            throw new Rejected(CostRejection.InvalidLimit, setting);
        }
    }

    private static decimal? OptionalUsd(IConfiguration configuration, string setting)
    {
        try
        {
            return LlmOptions.ParseUsd(configuration[setting], setting);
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

    private static long Volume(IConfiguration configuration, string setting, long minimum) => Volume(configuration[setting], setting, minimum);

    private static long Volume(string? raw, string setting, long minimum)
    {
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
    /// Every price entry by model, each field read from configuration exactly once into an immutable snapshot and
    /// validated, so the projection and the hash use the same declarations even if configuration reloads meanwhile, and
    /// an invalid entry gives no approval even for a model no step uses. An entry whose trimmed Model is blank or not a
    /// plain pinned <c>vendor/model</c> slug (a preset <c>@…</c>, a <c>:variant</c>, an <c>openrouter/…</c> router or any
    /// other malformed slug) gives invalid_price: grouping it apart could leave a lower declaration in force.
    /// </summary>
    private static Dictionary<string, List<PriceDeclaration>> Prices(IConfiguration configuration)
    {
        var byModel = new Dictionary<string, List<PriceDeclaration>>(StringComparer.Ordinal);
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
            if (string.IsNullOrEmpty(model)
                || model.StartsWith('@')
                || model.Contains(':', StringComparison.Ordinal)
                || model.StartsWith("openrouter/", StringComparison.Ordinal)
                || !PinnedSlug().IsMatch(model))
            {
                throw new Rejected(CostRejection.InvalidPrice, $"{entry.Path}:{nameof(RawPrice.Model)}");
            }

            if (!byModel.TryGetValue(model, out var list))
            {
                byModel[model] = list = [];
            }

            list.Add(Validated(raw));
        }

        return byModel;
    }

    /// <summary>
    /// One entry's fields checked: token rates positive (the output rate optional here, required for a chat model by
    /// <see cref="PriceOf"/>), overhead and RequestUsd at least 0, TokenBound utf8-bytes and Coverage all-charges.
    /// </summary>
    private static PriceDeclaration Validated(RawPrice entry)
    {
        var declaration = new PriceDeclaration(
            entry.Path,
            Amount(entry.InputUsdPerMillionTokens, entry.Path, nameof(RawPrice.InputUsdPerMillionTokens), required: true, positive: true),
            Amount(entry.OutputUsdPerMillionTokens, entry.Path, nameof(RawPrice.OutputUsdPerMillionTokens), required: false, positive: true),
            Amount(entry.RequestOverheadTokens, entry.Path, nameof(RawPrice.RequestOverheadTokens), required: true, positive: false),
            Amount(entry.RequestUsd, entry.Path, nameof(RawPrice.RequestUsd), required: true, positive: false));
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

        return declaration;
    }

    /// <summary>
    /// The price the projection uses for <paramref name="model"/>: the highest value of each field over its validated
    /// declarations. A chat model needs an output rate in every declaration.
    /// </summary>
    private static Price PriceOf(Dictionary<string, List<PriceDeclaration>> prices, string model, bool chat)
    {
        if (!prices.TryGetValue(model, out var declarations))
        {
            throw new Rejected(CostRejection.MissingPrice, PricesSection);
        }

        if (chat && declarations.FirstOrDefault(d => d.OutputUsdPerMillionTokens is null) is { } withoutOutput)
        {
            throw new Rejected(CostRejection.InvalidPrice, $"{withoutOutput.Path}:{nameof(RawPrice.OutputUsdPerMillionTokens)}");
        }

        return new Price(
            model,
            declarations.Max(d => d.InputUsdPerMillionTokens ?? 0m),
            declarations.Max(d => d.OutputUsdPerMillionTokens ?? 0m),
            declarations.Max(d => d.RequestOverheadTokens ?? 0m),
            declarations.Max(d => d.RequestUsd ?? 0m));
    }

    /// <summary>
    /// A finite invariant decimal of at least 0 that a <see cref="decimal"/> holds exactly: digits with an optional
    /// fraction and exponent, and no sign other than <c>+</c>. A minus sign is refused outright, even on a value that
    /// would round to zero (<c>-0</c>, <c>-1e-29</c>), and so are NaN, infinities and values a decimal can't hold
    /// exactly: more than 28 decimal places once trailing zeros are dropped, or digits scaled to those places above
    /// 79228162514264337593543950335 (2^96 - 1), so no declaration can turn into another number than the one written. A <paramref name="positive"/> field (a token rate) refuses zero too. An
    /// omitted field (absent from configuration) is invalid when required and null otherwise; a configured blank value
    /// is malformed, never read as omitted.
    /// </summary>
    private static decimal? Amount(string? raw, string path, string field, bool required, bool positive)
    {
        if (raw is null)
        {
            return required ? throw new Rejected(CostRejection.InvalidPrice, $"{path}:{field}") : null;
        }

        return ExactNonNegativeDecimal(raw.Trim()) is { } value && (!positive || value > 0m)
            ? value
            : throw new Rejected(CostRejection.InvalidPrice, $"{path}:{field}");
    }

    private const int MaxDecimalDigits = 28;

    /// <summary>The digits of <see cref="MaxMantissa"/>.</summary>
    private const int MaxMantissaDigits = 29;

    /// <summary>The largest mantissa a <see cref="decimal"/> holds: 2^96 - 1 = 79228162514264337593543950335.</summary>
    private static readonly BigInteger MaxMantissa = (BigInteger.One << 96) - 1;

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
        // A decimal holds the value exactly when its scale is at most 28 and the digits scaled to it fit in 96 bits.
        // Both are checked here, because decimal.Parse would round a value such as 8.0000000000000000000000000001.
        // The length check keeps the BigInteger small: more than 29 digits before the scale is applied can't fit.
        var scale = Math.Max(0L, -scaleExponent);
        if (scale > MaxDecimalDigits || significant.Length + scaleExponent + scale > MaxMantissaDigits)
        {
            return null;
        }

        var scaledMantissa = BigInteger.Parse(significant, NumberStyles.None, CultureInfo.InvariantCulture)
            * BigInteger.Pow(10, (int)(scaleExponent + scale));
        if (scaledMantissa > MaxMantissa)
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
        Dictionary<string, List<PriceDeclaration>> prices,
        IEnumerable<string> optionLines)
    {
        var lines = new List<string>
        {
            "format=3",
            $"base_url={baseUrl}",
            $"constant.budget_usd={Normalized(MonthlyBudgetUsd)}",
            $"constant.days_per_month={DaysPerMonth.ToString(CultureInfo.InvariantCulture)}",
            $"constant.max_snapshot_attempts={DeduplicationJob.MaxSnapshotAttempts.ToString(CultureInfo.InvariantCulture)}",
        };
        lines.AddRange(models.Select(m => $"model.{m.Key}={m.Model}"));
        lines.AddRange(limits.OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => $"limit.{l.Key}={l.Value.ToString(CultureInfo.InvariantCulture)}"));
        lines.AddRange(attempts.Select(a => $"attempts.{a.Key}={a.Value.ToString(CultureInfo.InvariantCulture)}"));
        lines.AddRange(volumes.Select(v => $"volume.{v.Key}={v.Value.ToString(CultureInfo.InvariantCulture)}"));
        // Every validated declaration of every model, priced or not: the same captured values the projection took its
        // maxima from, so a change to any entry (a lower duplicate or one for a model no step uses included) gives another
        // hash. TokenBound and Coverage have one accepted value each, so they are recorded as those. Entries are
        // canonicalized and sorted, so their order in configuration doesn't matter.
        foreach (var (model, modelDeclarations) in prices.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var declarations = modelDeclarations
                .Select(d => string.Join(
                    ';',
                    $"input={Canonical(d.InputUsdPerMillionTokens)}",
                    $"output={Canonical(d.OutputUsdPerMillionTokens)}",
                    $"overhead={Canonical(d.RequestOverheadTokens)}",
                    $"request_usd={Canonical(d.RequestUsd)}",
                    $"token_bound={Utf8BytesTokenBound}",
                    $"coverage={AllChargesCoverage}"))
                .Order(StringComparer.Ordinal);
            lines.AddRange(declarations.Select(d => $"price.{model}={d}"));
        }

        // Optional steps add assumptions only while enabled, preserving hashes for configurations without them.
        lines.AddRange(optionLines);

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
        string Path,
        decimal? InputUsdPerMillionTokens,
        decimal? OutputUsdPerMillionTokens,
        decimal? RequestOverheadTokens,
        decimal? RequestUsd);

    /// <summary>A model's price: the highest value of each field over its validated declarations (all of them are hashed).</summary>
    private sealed record Price(
        string Model,
        decimal InputUsdPerMillionTokens,
        decimal OutputUsdPerMillionTokens,
        decimal RequestOverheadTokens,
        decimal RequestUsd);

    private sealed class Rejected(string reason, string? setting) : Exception(reason)
    {
        public string Reason { get; } = reason;

        public string? Setting { get; } = setting;
    }
}
