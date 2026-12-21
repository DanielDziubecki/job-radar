using JobRadar.Core.Cv;
using JobRadar.Core.Extraction;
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

    /// <summary>Every prompt name, in upload order.</summary>
    public static IReadOnlyList<string> Names { get; } = [Extraction, Ranking, Screening, Tailoring];

    /// <summary>The embedded text of <paramref name="name"/>.</summary>
    public static string Text(string name) => name switch
    {
        Extraction => ExtractionJob.SystemPrompt,
        Ranking => RankingJob.SystemPrompt,
        Screening => OfferScreen.SystemPrompt,
        Tailoring => CvTailor.SystemPrompt,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown prompt name."),
    };
}
