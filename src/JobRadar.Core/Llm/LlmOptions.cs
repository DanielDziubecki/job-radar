using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Core.Llm;

/// <summary>
/// Settings under <c>Llm</c>: <c>Llm:BaseUrl</c>, <c>Llm:Steps:{Extraction,Ranking,Screening,Tailoring,MarketClassify,MarketFilters,MarketRerank,MarketAnswer,ApplicationHelper,GroundingJudge,SourceFilter,BoardSetup,CriteriaJudge}:Model</c> and
/// <c>Llm:Embeddings:Model</c>, and per chat step <c>Llm:Steps:&lt;Step&gt;:Reasoning</c> (only <c>off</c>, see
/// <see cref="StepReasoningOff"/>). The API key is not a setting here: it comes only from
/// <see cref="ILlmApiKeyProvider"/>. Model settings may be blank; a step fails only when it is used.
/// </summary>
public sealed class LlmOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Llm";

    /// <summary>The OpenRouter OpenAI-compatible endpoint, used when <c>Llm:BaseUrl</c> is blank.</summary>
    public const string DefaultBaseUrl = "https://openrouter.ai/api/v1";

    /// <summary>The setting name of the base URL.</summary>
    public const string BaseUrlSetting = "Llm:BaseUrl";

    /// <summary>The setting name a key in configuration would have; it is ignored (the key is read from the environment only).</summary>
    public const string ApiKeySetting = "Llm:ApiKey";

    /// <summary>The setting name of the pinned embedding model.</summary>
    public const string EmbeddingModelSetting = "Llm:Embeddings:Model";

    /// <summary>The base URL of the OpenAI-compatible API.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The model (or preset) per step.</summary>
    public LlmStepsOptions Steps { get; set; } = new();

    /// <summary>The pinned embedding model.</summary>
    public LlmModelOptions Embeddings { get; set; } = new();

    /// <summary>
    /// The per-path request limits under <c>Llm:Limits</c>, as raw setting values. An absent value takes its code
    /// default (<see cref="LlmLimits"/>); a blank or malformed value or one below 1 makes the path throw
    /// <see cref="LlmNotConfiguredException"/> naming the setting.
    /// </summary>
    public LlmLimitsOptions Limits { get; set; } = new();

    /// <summary>Binds the <c>Llm</c> section of <paramref name="configuration"/>.</summary>
    public static LlmOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new LlmOptions();
        configuration.GetSection(SectionName).Bind(options);
        return options;
    }

    /// <summary>The setting name of a step's model.</summary>
    public static string StepModelSetting(string step) => $"Llm:Steps:{StepSection(step)}:Model";

    /// <summary>The configured model of <paramref name="step"/>, or null when blank.</summary>
    public string? StepModel(string step)
    {
        var model = StepSection(step) switch
        {
            "Extraction" => Steps.Extraction.Model,
            "Ranking" => Steps.Ranking.Model,
            "Screening" => Steps.Screening.Model,
            "Tailoring" => Steps.Tailoring.Model,
            "MarketClassify" => Steps.MarketClassify.Model,
            "MarketFilters" => Steps.MarketFilters.Model,
            "MarketRerank" => Steps.MarketRerank.Model,
            "MarketAnswer" => Steps.MarketAnswer.Model,
            "ApplicationHelper" => Steps.ApplicationHelper.Model,
            "GroundingJudge" => Steps.GroundingJudge.Model,
            "SourceFilter" => Steps.SourceFilter.Model,
            "BoardSetup" => Steps.BoardSetup.Model,
            "CriteriaJudge" => Steps.CriteriaJudge.Model,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(model) ? null : model.Trim();
    }

    /// <summary>The setting name of a step's reasoning switch.</summary>
    public static string StepReasoningSetting(string step) => $"Llm:Steps:{StepSection(step)}:Reasoning";

    /// <summary>
    /// Whether <paramref name="step"/> asks for model reasoning to be switched off (<c>Llm:Steps:&lt;Step&gt;:Reasoning</c>
    /// = <c>off</c>, case-insensitive, trimmed). An absent setting is false. Any other value, blank included, throws
    /// <see cref="LlmNotConfiguredException"/> naming the setting; the message never holds the raw value.
    /// </summary>
    public bool StepReasoningOff(string step)
    {
        var raw = StepSection(step) switch
        {
            "Extraction" => Steps.Extraction.Reasoning,
            "Ranking" => Steps.Ranking.Reasoning,
            "Screening" => Steps.Screening.Reasoning,
            "Tailoring" => Steps.Tailoring.Reasoning,
            "MarketClassify" => Steps.MarketClassify.Reasoning,
            "MarketFilters" => Steps.MarketFilters.Reasoning,
            "MarketRerank" => Steps.MarketRerank.Reasoning,
            "MarketAnswer" => Steps.MarketAnswer.Reasoning,
            "ApplicationHelper" => Steps.ApplicationHelper.Reasoning,
            "GroundingJudge" => Steps.GroundingJudge.Reasoning,
            "SourceFilter" => Steps.SourceFilter.Reasoning,
            "BoardSetup" => Steps.BoardSetup.Reasoning,
            "CriteriaJudge" => Steps.CriteriaJudge.Reasoning,
            _ => null,
        };
        if (raw is null)
        {
            return false;
        }

        if (!string.Equals(raw.Trim(), "off", StringComparison.OrdinalIgnoreCase))
        {
            throw new LlmNotConfiguredException(StepReasoningSetting(step), "must be off or absent");
        }

        return true;
    }

    /// <summary>The configured embedding model, or null when blank.</summary>
    public string? EmbeddingModel =>
        string.IsNullOrWhiteSpace(Embeddings.Model) ? null : Embeddings.Model.Trim();

    /// <summary>
    /// The effective limits of a chat <paramref name="step"/>: each configured value, or its default when absent.
    /// Throws <see cref="LlmNotConfiguredException"/> naming the setting when a value is malformed or below 1.
    /// </summary>
    public LlmChatLimits ChatLimits(string step)
    {
        var (limits, defaults) = StepSection(step) switch
        {
            "Extraction" => (Limits.Extraction, LlmLimits.Extraction),
            "Screening" => (Limits.Screening, LlmLimits.Screening),
            "Tailoring" => (Limits.Tailoring, LlmLimits.Tailoring),
            "MarketClassify" => (Limits.MarketClassify, LlmLimits.MarketClassify),
            "MarketFilters" => (Limits.MarketFilters, LlmLimits.MarketFilters),
            "MarketRerank" => (Limits.MarketRerank, LlmLimits.MarketRerank),
            "MarketAnswer" => (Limits.MarketAnswer, LlmLimits.MarketAnswer),
            "ApplicationHelper" => (Limits.ApplicationHelper, LlmLimits.ApplicationHelper),
            "GroundingJudge" => (Limits.GroundingJudge, LlmLimits.GroundingJudge),
            "SourceFilter" => (Limits.SourceFilter, LlmLimits.SourceFilter),
            "BoardSetup" => (Limits.BoardSetup, LlmLimits.BoardSetup),
            _ => (Limits.Ranking, LlmLimits.Ranking),
        };
        return new LlmChatLimits(
            Effective(limits.MaxInputTokens, LlmLimits.MaxInputTokensSetting(step), defaults.MaxInputTokens),
            Effective(limits.MaxOutputTokens, LlmLimits.MaxOutputTokensSetting(step), defaults.MaxOutputTokens));
    }

    /// <summary>
    /// The effective largest request body of the criteria judge, in UTF-8 bytes (<c>Llm:Limits:CriteriaJudge:MaxInputTokens</c>,
    /// default <see cref="LlmLimits.CriteriaJudgeMaxInputBytes"/>); throws like <see cref="ChatLimits"/>.
    /// </summary>
    public int CriteriaJudgeMaxInputBytes() => Effective(
        Limits.CriteriaJudge.MaxInputTokens, LlmLimits.MaxInputTokensSetting(LlmSteps.CriteriaJudge), LlmLimits.CriteriaJudgeMaxInputBytes);

    /// <summary>The effective embedding limits; throws like <see cref="ChatLimits"/>.</summary>
    public LlmEmbeddingLimits EmbeddingLimits() => new(
        Effective(Limits.Embeddings.MaxInputTokens, LlmLimits.EmbeddingMaxInputTokensSetting, LlmLimits.Embeddings.MaxInputTokens),
        Effective(Limits.Embeddings.MaxBatchSize, LlmLimits.EmbeddingMaxBatchSizeSetting, LlmLimits.Embeddings.MaxBatchSize));

    /// <summary>
    /// Parses a limit's raw value: an invariant whole number from 1 to <see cref="int.MaxValue"/>. Returns null only
    /// when the setting is absent; an explicitly blank value, like a malformed or out-of-range one, throws
    /// <see cref="LlmNotConfiguredException"/> naming <paramref name="setting"/>, so clearing a cap never silently
    /// restores the higher default. The message never holds the raw value.
    /// </summary>
    public static int? ParseLimit(string? raw, string setting)
    {
        if (raw is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(raw)
            || !int.TryParse(raw.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) || value < 1)
        {
            throw new LlmNotConfiguredException(setting, "must be a whole number of at least 1");
        }

        return value;
    }

    private static int Effective(string? raw, string setting, int fallback) => ParseLimit(raw, setting) ?? fallback;

    /// <summary>
    /// The effective caps of one board setup (<see cref="LlmLimits.BoardSetupMaxCallsSetting"/>, default 30, and
    /// <see cref="LlmLimits.BoardSetupMaxUsdSetting"/>, default 0.20); throws like <see cref="ChatLimits"/>.
    /// </summary>
    public LlmBoardSetupCaps BoardSetupCaps() => new(
        Effective(Limits.BoardSetup.MaxCalls, LlmLimits.BoardSetupMaxCallsSetting, LlmLimits.BoardSetupMaxCalls),
        ParseUsd(Limits.BoardSetup.MaxUsd, LlmLimits.BoardSetupMaxUsdSetting) ?? LlmLimits.BoardSetupMaxUsd);

    /// <summary>
    /// Parses a USD cap: an invariant decimal above 0 with no sign or exponent. Returns null only when the setting is
    /// absent; a blank, malformed or non-positive value throws <see cref="LlmNotConfiguredException"/> naming
    /// <paramref name="setting"/>. The message never holds the raw value.
    /// </summary>
    public static decimal? ParseUsd(string? raw, string setting)
    {
        if (raw is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(raw)
            || !decimal.TryParse(raw.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) || value <= 0m)
        {
            throw new LlmNotConfiguredException(setting, "must be a decimal above 0");
        }

        return value;
    }

    /// <summary>
    /// Validates <see cref="BaseUrl"/> (blank means <see cref="DefaultBaseUrl"/>): an absolute HTTPS URL with no
    /// userinfo, query or fragment. Returns null and the cleaned URL (no trailing slash), or a reason that
    /// never contains the raw value.
    /// </summary>
    public string? ValidateBaseUrl(out Uri? baseUri)
    {
        baseUri = null;
        var trimmed = string.IsNullOrWhiteSpace(BaseUrl) ? DefaultBaseUrl : BaseUrl.Trim();
        // On Unix "/path" parses as an absolute file URI; it is still not an endpoint.
        if (trimmed.StartsWith('/') || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return "malformed: not an absolute URI";
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return "HTTPS required";
        }

        // Uri drops an empty userinfo ("https://@host"), so the raw authority is checked too.
        if (uri.UserInfo.Length > 0 || RawAuthority(trimmed).Contains('@', StringComparison.Ordinal))
        {
            return "credentials not allowed in the URL";
        }

        if (uri.Query.Length > 0 || trimmed.Contains('?', StringComparison.Ordinal))
        {
            return "query string not allowed in the URL";
        }

        if (uri.Fragment.Length > 0 || trimmed.Contains('#', StringComparison.Ordinal))
        {
            return "fragment not allowed in the URL";
        }

        baseUri = new Uri($"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath.TrimEnd('/')}");
        return null;
    }

    private static string StepSection(string step) => step switch
    {
        LlmSteps.Extraction => "Extraction",
        LlmSteps.Ranking => "Ranking",
        LlmSteps.Screening => "Screening",
        LlmSteps.Tailoring => "Tailoring",
        LlmSteps.MarketClassify => "MarketClassify",
        LlmSteps.MarketFilters => "MarketFilters",
        LlmSteps.MarketRerank => "MarketRerank",
        LlmSteps.MarketAnswer => "MarketAnswer",
        LlmSteps.ApplicationHelper => "ApplicationHelper",
        LlmSteps.GroundingJudge => "GroundingJudge",
        LlmSteps.SourceFilter => "SourceFilter",
        LlmSteps.BoardSetup => "BoardSetup",
        LlmSteps.CriteriaJudge => "CriteriaJudge",
        _ => throw new ArgumentOutOfRangeException(nameof(step), step, "Unknown LLM step."),
    };

    private static string RawAuthority(string absoluteUri)
    {
        var start = absoluteUri.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        start += 3;
        var end = absoluteUri.IndexOfAny(['/', '?', '#'], start);
        return end < 0 ? absoluteUri[start..] : absoluteUri[start..end];
    }
}

/// <summary>Raw settings under <c>Llm:Limits</c>; read through <see cref="LlmOptions.ChatLimits"/> and <see cref="LlmOptions.EmbeddingLimits"/>.</summary>
public sealed class LlmLimitsOptions
{
    /// <summary>The extraction chat limits.</summary>
    public LlmChatLimitsOptions Extraction { get; set; } = new();

    /// <summary>The ranking chat limits.</summary>
    public LlmChatLimitsOptions Ranking { get; set; } = new();

    /// <summary>The screening chat limits.</summary>
    public LlmChatLimitsOptions Screening { get; set; } = new();

    /// <summary>The tailoring chat limits.</summary>
    public LlmChatLimitsOptions Tailoring { get; set; } = new();

    /// <summary>The market-question classify step's chat limits.</summary>
    public LlmChatLimitsOptions MarketClassify { get; set; } = new();

    /// <summary>The market-question filters step's chat limits.</summary>
    public LlmChatLimitsOptions MarketFilters { get; set; } = new();

    /// <summary>The market-question rerank step's chat limits.</summary>
    public LlmChatLimitsOptions MarketRerank { get; set; } = new();

    /// <summary>The market-question answer step's chat limits.</summary>
    public LlmChatLimitsOptions MarketAnswer { get; set; } = new();

    /// <summary>The application helper step's chat limits.</summary>
    public LlmChatLimitsOptions ApplicationHelper { get; set; } = new();

    /// <summary>The grounding eval judge step's chat limits.</summary>
    public LlmChatLimitsOptions GroundingJudge { get; set; } = new();

    /// <summary>The source-filter step's chat limits.</summary>
    public LlmChatLimitsOptions SourceFilter { get; set; } = new();

    /// <summary>The board-setup step's chat limits and its per-setup cost caps.</summary>
    public LlmBoardSetupLimitsOptions BoardSetup { get; set; } = new();

    /// <summary>The criteria judge's input limit (the Decisions API takes no output cap).</summary>
    public LlmInputLimitOptions CriteriaJudge { get; set; } = new();

    /// <summary>The embedding limits.</summary>
    public LlmEmbeddingLimitsOptions Embeddings { get; set; } = new();
}

/// <summary>Raw limits of one chat step.</summary>
public class LlmChatLimitsOptions
{
    /// <summary>The largest complete request body, in UTF-8 bytes (an upper bound on input tokens).</summary>
    public string? MaxInputTokens { get; set; }

    /// <summary>The output cap sent as <c>max_tokens</c>.</summary>
    public string? MaxOutputTokens { get; set; }
}

/// <summary>
/// The raw board-setup limits: the chat limits of the setup call, plus the caps of one whole setup (the setup calls and
/// the test read's judge calls together): <c>MaxCalls</c> model calls and <c>MaxUsd</c> reported USD.
/// </summary>
public sealed class LlmBoardSetupLimitsOptions : LlmChatLimitsOptions
{
    /// <summary>The most model calls one setup makes.</summary>
    public string? MaxCalls { get; set; }

    /// <summary>The reported USD at or above which one setup makes no further call.</summary>
    public string? MaxUsd { get; set; }
}

/// <summary>The effective caps of one board setup.</summary>
public sealed record LlmBoardSetupCaps(int MaxCalls, decimal MaxUsd);

/// <summary>The raw input limit of a step that has no output cap.</summary>
public sealed class LlmInputLimitOptions
{
    /// <summary>The largest complete request body, in UTF-8 bytes (an upper bound on input tokens).</summary>
    public string? MaxInputTokens { get; set; }
}

/// <summary>Raw embedding limits.</summary>
public sealed class LlmEmbeddingLimitsOptions
{
    /// <summary>The largest single input, in UTF-8 bytes (an upper bound on its tokens).</summary>
    public string? MaxInputTokens { get; set; }

    /// <summary>The most inputs in one <c>/embeddings</c> request.</summary>
    public string? MaxBatchSize { get; set; }
}

/// <summary>The effective limits of a chat step.</summary>
public sealed record LlmChatLimits(int MaxInputTokens, int MaxOutputTokens);

/// <summary>The effective embedding limits.</summary>
public sealed record LlmEmbeddingLimits(int MaxInputTokens, int MaxBatchSize);

/// <summary>The built-in limit defaults (code only) and the setting names.</summary>
public static class LlmLimits
{
    /// <summary>The setting of the embedding input limit.</summary>
    public const string EmbeddingMaxInputTokensSetting = "Llm:Limits:Embeddings:MaxInputTokens";

    /// <summary>The setting of the embedding batch size.</summary>
    public const string EmbeddingMaxBatchSizeSetting = "Llm:Limits:Embeddings:MaxBatchSize";

    /// <summary>The extraction defaults.</summary>
    public static LlmChatLimits Extraction { get; } = new(64000, 4096);

    /// <summary>The ranking defaults.</summary>
    public static LlmChatLimits Ranking { get; } = new(64000, 2048);

    /// <summary>The screening defaults.</summary>
    public static LlmChatLimits Screening { get; } = new(64000, 256);

    /// <summary>The tailoring defaults.</summary>
    public static LlmChatLimits Tailoring { get; } = new(64000, 4096);

    /// <summary>The market classify defaults: a short JSON kind/tool answer.</summary>
    public static LlmChatLimits MarketClassify { get; } = new(16000, 256);

    /// <summary>The market filters defaults: a short JSON filters answer.</summary>
    public static LlmChatLimits MarketFilters { get; } = new(16000, 512);

    /// <summary>The market rerank defaults: a JSON list of offer ids.</summary>
    public static LlmChatLimits MarketRerank { get; } = new(64000, 512);

    /// <summary>The market answer defaults: JSON claims with citations.</summary>
    public static LlmChatLimits MarketAnswer { get; } = new(64000, 2048);

    /// <summary>The application helper defaults: JSON claims with citations, like tailoring.</summary>
    public static LlmChatLimits ApplicationHelper { get; } = new(64000, 4096);

    /// <summary>The grounding judge defaults: a one-number JSON score.</summary>
    public static LlmChatLimits GroundingJudge { get; } = new(16000, 64);

    /// <summary>The source-filter defaults: a short JSON list of criteria from one sentence.</summary>
    public static LlmChatLimits SourceFilter { get; } = new(16000, 1024);

    /// <summary>The board-setup defaults: up to six capped pages in, one JSON read plan out.</summary>
    public static LlmChatLimits BoardSetup { get; } = new(400000, 2048);

    /// <summary>The setting of the most model calls one board setup makes.</summary>
    public const string BoardSetupMaxCallsSetting = "Llm:Limits:BoardSetup:MaxCalls";

    /// <summary>The setting of the reported USD at which one board setup stops.</summary>
    public const string BoardSetupMaxUsdSetting = "Llm:Limits:BoardSetup:MaxUsd";

    /// <summary>The default of <see cref="BoardSetupMaxCallsSetting"/>.</summary>
    public const int BoardSetupMaxCalls = 30;

    /// <summary>The default of <see cref="BoardSetupMaxUsdSetting"/>.</summary>
    public const decimal BoardSetupMaxUsd = 0.20m;

    /// <summary>The criteria judge default: one offer and a few short questions, in UTF-8 bytes.</summary>
    public const int CriteriaJudgeMaxInputBytes = 16000;

    /// <summary>The embedding defaults.</summary>
    public static LlmEmbeddingLimits Embeddings { get; } = new(8000, 16);

    /// <summary>All six limit settings.</summary>
    public static IReadOnlyList<string> AllSettings { get; } =
    [
        MaxInputTokensSetting(LlmSteps.Extraction),
        MaxOutputTokensSetting(LlmSteps.Extraction),
        MaxInputTokensSetting(LlmSteps.Ranking),
        MaxOutputTokensSetting(LlmSteps.Ranking),
        EmbeddingMaxInputTokensSetting,
        EmbeddingMaxBatchSizeSetting,
    ];

    /// <summary>The setting of a chat step's input limit.</summary>
    public static string MaxInputTokensSetting(string step) => $"Llm:Limits:{StepName(step)}:MaxInputTokens";

    /// <summary>The setting of a chat step's output limit.</summary>
    public static string MaxOutputTokensSetting(string step) => $"Llm:Limits:{StepName(step)}:MaxOutputTokens";

    private static string StepName(string step) => step switch
    {
        LlmSteps.Extraction => "Extraction",
        LlmSteps.Ranking => "Ranking",
        LlmSteps.Screening => "Screening",
        LlmSteps.Tailoring => "Tailoring",
        LlmSteps.MarketClassify => "MarketClassify",
        LlmSteps.MarketFilters => "MarketFilters",
        LlmSteps.MarketRerank => "MarketRerank",
        LlmSteps.MarketAnswer => "MarketAnswer",
        LlmSteps.ApplicationHelper => "ApplicationHelper",
        LlmSteps.GroundingJudge => "GroundingJudge",
        LlmSteps.SourceFilter => "SourceFilter",
        LlmSteps.BoardSetup => "BoardSetup",
        LlmSteps.CriteriaJudge => "CriteriaJudge",
        _ => throw new ArgumentOutOfRangeException(nameof(step), step, "Unknown LLM step."),
    };
}

/// <summary>Settings under <c>Llm:Steps</c>.</summary>
public sealed class LlmStepsOptions
{
    /// <summary>The extraction step.</summary>
    public LlmModelOptions Extraction { get; set; } = new();

    /// <summary>The ranking step.</summary>
    public LlmModelOptions Ranking { get; set; } = new();

    /// <summary>The screening step.</summary>
    public LlmModelOptions Screening { get; set; } = new();

    /// <summary>The CV tailoring step.</summary>
    public LlmModelOptions Tailoring { get; set; } = new();

    /// <summary>The market-question classify step.</summary>
    public LlmModelOptions MarketClassify { get; set; } = new();

    /// <summary>The market-question filters step.</summary>
    public LlmModelOptions MarketFilters { get; set; } = new();

    /// <summary>The market-question rerank step.</summary>
    public LlmModelOptions MarketRerank { get; set; } = new();

    /// <summary>The market-question answer step.</summary>
    public LlmModelOptions MarketAnswer { get; set; } = new();

    /// <summary>The grounded application helper step (the strong model).</summary>
    public LlmModelOptions ApplicationHelper { get; set; } = new();

    /// <summary>The grounding eval's relevance judge (a cheap model).</summary>
    public LlmModelOptions GroundingJudge { get; set; } = new();

    /// <summary>The source-filter step: reads the owner's plain-text board filter into criteria (a cheap model).</summary>
    public LlmModelOptions SourceFilter { get; set; } = new();

    /// <summary>The board-setup step: works out a read plan from a job board's own pages.</summary>
    public LlmModelOptions BoardSetup { get; set; } = new();

    /// <summary>The criteria judge: Jev on OpenRouter's Decisions API, one verdict per non-numeric source criterion.</summary>
    public LlmModelOptions CriteriaJudge { get; set; } = new();
}

/// <summary>One model setting.</summary>
public sealed class LlmModelOptions
{
    /// <summary>The OpenRouter model slug or preset, passed through as is.</summary>
    public string? Model { get; set; }

    /// <summary>The raw reasoning switch of a chat step: absent, or <c>off</c>; read through <see cref="LlmOptions.StepReasoningOff"/>.</summary>
    public string? Reasoning { get; set; }
}

/// <summary>The step names; each keys one <c>IChatClient</c> registration.</summary>
public static class LlmSteps
{
    /// <summary>Structured extraction of offers.</summary>
    public const string Extraction = "extraction";

    /// <summary>LLM scoring of offers.</summary>
    public const string Ranking = "ranking";

    /// <summary>Cheap-model screening of offers before strong ranking.</summary>
    public const string Screening = "screening";

    /// <summary>CV tailoring for one offer.</summary>
    public const string Tailoring = "tailoring";

    /// <summary>Market question: lookup or aggregate (and which aggregate tool).</summary>
    public const string MarketClassify = "market-classify";

    /// <summary>Market question: the offer search filters as JSON.</summary>
    public const string MarketFilters = "market-filters";

    /// <summary>Market question: the reranked retrieved offers.</summary>
    public const string MarketRerank = "market-rerank";

    /// <summary>Market question: the cited answer claims.</summary>
    public const string MarketAnswer = "market-answer";

    /// <summary>Application helper: grounded fit claims, talking points and an optional cover letter for one offer.</summary>
    public const string ApplicationHelper = "application-helper";

    /// <summary>Grounding eval: the 1–5 relevance of one helper claim to the offer.</summary>
    public const string GroundingJudge = "grounding-judge";

    /// <summary>Sources: the owner's plain-text board filter read into criteria.</summary>
    public const string SourceFilter = "source-filter";

    /// <summary>Sources: a read plan worked out from a job board's own pages (profile data: carries the owner's criteria).</summary>
    public const string BoardSetup = "board-setup";

    /// <summary>Criteria: an offer judged against its source's non-numeric criteria (Decisions API, not a chat client).</summary>
    public const string CriteriaJudge = "criteria-judge";
}

/// <summary>Thrown when an LLM step runs but a setting it needs (key, base URL or model) is missing or invalid.</summary>
public sealed class LlmNotConfiguredException : InvalidOperationException
{
    /// <summary>Creates the exception for <paramref name="setting"/>.</summary>
    public LlmNotConfiguredException(string setting, string problem)
        : base($"LLM access is not configured: {setting} {problem}.")
    {
        Setting = setting;
    }

    /// <summary>The setting that is missing or invalid.</summary>
    public string Setting { get; }
}

/// <summary>
/// Thrown before anything is sent when a request is over its path's limit: a chat body larger than the step's
/// <c>MaxInputTokens</c> in UTF-8 bytes, or an embedding input larger than <c>Llm:Limits:Embeddings:MaxInputTokens</c>.
/// Nothing is truncated. The message names the step and the setting only, never request text.
/// </summary>
public sealed class LlmInputTooLargeException : Exception
{
    /// <summary>The failure reason code the jobs store for an offer whose request is too large.</summary>
    public const string ReasonCode = "input_too_large";

    /// <summary>The step name of embedding requests.</summary>
    public const string EmbeddingsStep = "embeddings";

    /// <summary>Creates the exception for <paramref name="step"/> and the limit <paramref name="setting"/>.</summary>
    public LlmInputTooLargeException(string step, string setting)
        : base($"The {step} request is larger than {setting} allows; it was not sent.")
    {
        Step = step;
        Setting = setting;
    }

    /// <summary>The step: a chat step name (<see cref="LlmSteps"/>) or embeddings.</summary>
    public string Step { get; }

    /// <summary>The limit setting.</summary>
    public string Setting { get; }
}

/// <summary>
/// Thrown when OpenRouter answers with an error or the call fails on the way. Carries the HTTP status but
/// never the response body, which may echo the request.
/// </summary>
public sealed class LlmRequestFailedException : Exception
{
    /// <summary>Creates the exception for an HTTP status or, when it is null, for a failure of type <paramref name="failure"/>.</summary>
    public LlmRequestFailedException(int? status, string failure)
        : base(status is { } code
            ? $"The OpenRouter request failed with HTTP status {code}."
            : $"The OpenRouter request failed ({failure}).")
    {
        Status = status;
    }

    /// <summary>The HTTP status, when there was a response.</summary>
    public int? Status { get; }
}

/// <summary>Supplies the OpenRouter API key. A host or a test can register its own.</summary>
public interface ILlmApiKeyProvider
{
    /// <summary>The key, or null when none is set.</summary>
    string? GetApiKey();
}

/// <summary>The default: the process environment variable <c>Llm__ApiKey</c>, never a configuration file or argument.</summary>
public sealed class EnvironmentLlmApiKeyProvider : ILlmApiKeyProvider
{
    /// <summary>The environment variable that holds the key.</summary>
    public const string VariableName = "Llm__ApiKey";

    /// <inheritdoc />
    public string? GetApiKey()
    {
        var value = Environment.GetEnvironmentVariable(VariableName);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
