using System.Globalization;
using JobRadar.Core.Market;

namespace JobRadar.Worker.MarketEval;

/// <summary>
/// The five metrics; each is null when it does not apply to the question (or questions) it describes.
/// </summary>
public sealed record MarketEvalScores(
    double? Recall,
    double? Precision,
    double? NumericMatch,
    double? NotEnoughDataAccuracy,
    double? CitationShare);

/// <summary>One question's outcome: its scores and, when the service threw, the exception type only.</summary>
public sealed record MarketEvalQuestionResult(string Id, MarketEvalQuestionKind Kind, MarketEvalScores Scores, string? Error);

/// <summary>
/// The pure scoring rules of docs/MARKET_EVAL.md: recall and precision over distinct normalized URLs, numeric match
/// within tolerance, NotEnoughData accuracy, and citation share per answer (Daniel's decision on #131: an answer is
/// cited when it carries at least one offer citation or SQL result; per-claim citations wait for #129).
/// </summary>
public static class MarketEvalScorer
{
    /// <summary>Scores one answer against its question; a null answer (the service threw) scores 0 on its metrics.</summary>
    public static MarketEvalScores ScoreQuestion(MarketEvalQuestion question, MarketAnswer? answer)
    {
        if (answer is null)
        {
            return Zeros(question.Kind);
        }

        // Daniel's decision on #131: citation share is per answer; an SQL result cites the number it shows.
        var cited = answer.Citations.Count > 0 || answer.SqlResults.Count > 0;
        double? citationShare = answer.Status == MarketAnswerStatus.Answered ? (cited ? 1d : 0d) : null;
        if (answer.Status == MarketAnswerStatus.NotEnoughData)
        {
            return question.Kind == MarketEvalQuestionKind.NotEnoughData
                ? new MarketEvalScores(null, null, null, 1d, null)
                : Zeros(question.Kind);
        }

        return question.Kind switch
        {
            MarketEvalQuestionKind.Sources => ScoreSources(question, answer, citationShare),
            MarketEvalQuestionKind.Aggregate => new MarketEvalScores(null, null, NumericMatch(question, answer), null, citationShare),
            _ => new MarketEvalScores(null, null, null, 0d, citationShare),
        };
    }

    /// <summary>Each overall metric is the mean over the questions it applies to; null when no question applies.</summary>
    public static MarketEvalScores Overall(IReadOnlyList<MarketEvalQuestionResult> results) => new(
        Mean(results.Select(r => r.Scores.Recall)),
        Mean(results.Select(r => r.Scores.Precision)),
        Mean(results.Select(r => r.Scores.NumericMatch)),
        Mean(results.Select(r => r.Scores.NotEnoughDataAccuracy)),
        Mean(results.Select(r => r.Scores.CitationShare)));

    /// <summary>True when every non-null overall metric reaches its threshold.</summary>
    public static bool Passes(MarketEvalScores overall, MarketEvalThresholds thresholds) =>
        Met(overall.Recall, thresholds.MinRecall)
        && Met(overall.Precision, thresholds.MinPrecision)
        && Met(overall.NumericMatch, thresholds.MinNumericMatch)
        && Met(overall.NotEnoughDataAccuracy, thresholds.MinNotEnoughDataAccuracy)
        && Met(overall.CitationShare, thresholds.MinCitationShare);

    private static MarketEvalScores Zeros(MarketEvalQuestionKind kind) => kind switch
    {
        MarketEvalQuestionKind.Sources => new MarketEvalScores(0d, 0d, null, null, null),
        MarketEvalQuestionKind.Aggregate => new MarketEvalScores(null, null, 0d, null, null),
        _ => new MarketEvalScores(null, null, null, 0d, null),
    };

    private static MarketEvalScores ScoreSources(MarketEvalQuestion question, MarketAnswer answer, double? citationShare)
    {
        // Distinct normalized URLs: a repeated citation of one offer counts once (spec critique).
        var expected = question.ExpectedSources.Select(NormalizeUrl).ToHashSet(StringComparer.Ordinal);
        var citedUrls = answer.Citations.Select(c => NormalizeUrl(c.Url)).ToHashSet(StringComparer.Ordinal);
        var matched = citedUrls.Count(expected.Contains);
        var recall = (double)matched / expected.Count;
        var precision = citedUrls.Count == 0 ? 0d : (double)matched / citedUrls.Count;
        return new MarketEvalScores(recall, precision, null, null, citationShare);
    }

    /// <summary>URLs match after trimming whitespace and one trailing '/'.</summary>
    private static string NormalizeUrl(string url)
    {
        var trimmed = url.Trim();
        return trimmed.EndsWith('/') ? trimmed[..^1] : trimmed;
    }

    private static double NumericMatch(MarketEvalQuestion question, MarketAnswer answer)
    {
        if (question.ExpectedNumber is not { } expected)
        {
            return 0d;
        }

        foreach (var result in answer.SqlResults)
        {
            foreach (var row in result.Rows)
            {
                foreach (var cell in row)
                {
                    if (double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                        && Math.Abs(number - expected.Value) <= expected.Tolerance)
                    {
                        return 1d;
                    }
                }
            }
        }

        return 0d;
    }

    private static double? Mean(IEnumerable<double?> values)
    {
        var sum = 0d;
        var count = 0;
        foreach (var value in values)
        {
            if (value is { } score)
            {
                sum += score;
                count++;
            }
        }

        return count == 0 ? null : sum / count;
    }

    private static bool Met(double? score, double minimum) => score is null || score >= minimum;
}
