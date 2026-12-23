using JobRadar.Core.Cv;
using JobRadar.Core.Extraction;
using JobRadar.Core.Grounding;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Market;
using JobRadar.Core.Ranking;

namespace JobRadar.Core.Llm;

/// <summary>
/// The embedded repo copies of the step prompts, the fallback when Langfuse is unreachable and the source
/// the <c>push-prompts</c> command uploads. The prompt names are the embedded file stems.
/// </summary>
public static class EmbeddedPrompts
{
    /// <summary>The extraction prompt's name.</summary>
    public const string Extraction = "extraction";

    /// <summary>The ranking prompt's name.</summary>
    public const string Ranking = "ranking";

    /// <summary>The screening prompt's name.</summary>
    public const string Screening = "screening";

    /// <summary>The tailoring prompt's name.</summary>
    public const string Tailoring = "tailoring";

    /// <summary>The market-question classify prompt's name.</summary>
    public const string MarketClassify = "market-classify";

    /// <summary>The market-question filters prompt's name.</summary>
    public const string MarketFilters = "market-filters";

    /// <summary>The market-question rerank prompt's name.</summary>
    public const string MarketRerank = "market-rerank";

    /// <summary>The market-question answer prompt's name.</summary>
    public const string MarketAnswer = "market-answer";

    /// <summary>The application helper prompt's name.</summary>
    public const string ApplicationHelper = "application-helper";

    /// <summary>The grounding eval's relevance judge prompt's name.</summary>
    public const string GroundingJudge = "grounding-judge";

    /// <summary>The source-filter prompt's name.</summary>
    public const string SourceFilter = "source-filter";

    /// <summary>The board-fields prompt's name.</summary>
    public const string BoardFields = "board-fields";

    /// <summary>The board-setup prompt's name.</summary>
    public const string BoardSetup = "board-setup";

    /// <summary>Every prompt name, in upload order.</summary>
    public static IReadOnlyList<string> Names { get; } =
        [Extraction, Ranking, Screening, Tailoring, MarketClassify, MarketFilters, MarketRerank, MarketAnswer, ApplicationHelper, GroundingJudge, SourceFilter, BoardFields, BoardSetup];

    /// <summary>The embedded text of <paramref name="name"/>.</summary>
    public static string Text(string name) => name switch
    {
        Extraction => ExtractionJob.SystemPrompt,
        Ranking => RankingJob.SystemPrompt,
        Screening => OfferScreen.SystemPrompt,
        Tailoring => CvTailor.SystemPrompt,
        MarketClassify or MarketFilters or MarketRerank or MarketAnswer => MarketPrompts.Text(name),
        ApplicationHelper => Grounding.ApplicationHelper.SystemPrompt,
        GroundingJudge => Grounding.GroundingEval.JudgePrompt,
        SourceFilter => SourceFilterParser.SystemPrompt,
        BoardFields => BoardFieldsStep.SystemPrompt,
        BoardSetup => BoardSetupAnalyzer.SystemPrompt,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown prompt name."),
    };
}
