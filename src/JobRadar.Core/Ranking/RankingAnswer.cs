using System.Text.Json;
using Microsoft.Extensions.AI;

namespace JobRadar.Core.Ranking;

/// <summary>A validated ranking answer: a 0–100 score, one paragraph of reason and the missing skills.</summary>
public sealed record RankingAnswer(int Score, string Reason, IReadOnlyList<string> Gaps);

/// <summary>The outcome of <see cref="RankingAnswerParser.Parse"/>: a valid answer, or a fixed failure reason code.</summary>
public sealed record RankingParseResult(RankingAnswer? Answer, string? FailureReason)
{
    internal static RankingParseResult Fail(string reason) => new(null, reason);
}

/// <summary>
/// Parses and validates the ranking model's answer. Never throws on model output: every problem gives a fixed
/// failure reason code, never any text from the answer, the profile or the offer.
/// </summary>
public static class RankingAnswerParser
{
    /// <summary>The lowest allowed score.</summary>
    public const int MinScore = 0;

    /// <summary>The highest allowed score.</summary>
    public const int MaxScore = 100;

    /// <summary>The longest allowed reason, in characters.</summary>
    public const int MaxReasonLength = 1200;

    /// <summary>The most gaps allowed.</summary>
    public const int MaxGaps = 20;

    /// <summary>The longest allowed gap, in characters.</summary>
    public const int MaxGapLength = 100;

    private const string SchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["score", "reason", "gaps"],
          "properties": {
            "score": { "type": "integer", "minimum": 0, "maximum": 100 },
            "reason": { "type": "string" },
            "gaps": { "type": "array", "items": { "type": "string" }, "maxItems": 20 }
          }
        }
        """;

    /// <summary>The JSON schema the model must answer with, sent as the response format.</summary>
    public static ChatResponseFormat ResponseFormat { get; } = ChatResponseFormat.ForJsonSchema(
        JsonDocument.Parse(SchemaJson).RootElement.Clone(),
        "offer_ranking",
        "The fit score of one job offer for one profile, with the reason and the missing skills.");

    /// <summary>Parses and validates <paramref name="answer"/>.</summary>
    public static RankingParseResult Parse(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return RankingParseResult.Fail("answer_empty");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            return RankingParseResult.Fail("answer_not_json");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return RankingParseResult.Fail("answer_not_object");
            }

            // A property lookup unescapes member names, so an undecodable one would throw below.
            foreach (var property in root.EnumerateObject())
            {
                try
                {
                    _ = property.Name;
                }
                catch (InvalidOperationException)
                {
                    return RankingParseResult.Fail("answer_property_name_not_decodable");
                }
            }

            return Validate(root);
        }
    }

    private static RankingParseResult Validate(JsonElement root)
    {
        if (!root.TryGetProperty("score", out var scoreElement))
        {
            return RankingParseResult.Fail("score_missing");
        }

        if (scoreElement.ValueKind != JsonValueKind.Number || !scoreElement.TryGetInt64(out var score))
        {
            return RankingParseResult.Fail("score_not_integer");
        }

        if (score is < MinScore or > MaxScore)
        {
            return RankingParseResult.Fail("score_out_of_range");
        }

        if (!root.TryGetProperty("reason", out var reasonElement))
        {
            return RankingParseResult.Fail("reason_missing");
        }

        if (reasonElement.ValueKind != JsonValueKind.String || !TryGetString(reasonElement, out var reason))
        {
            return RankingParseResult.Fail("reason_not_string");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return RankingParseResult.Fail("reason_blank");
        }

        if (reason.Length > MaxReasonLength)
        {
            return RankingParseResult.Fail("reason_too_long");
        }

        if (HasBlankLine(reason))
        {
            return RankingParseResult.Fail("reason_not_one_paragraph");
        }

        if (!root.TryGetProperty("gaps", out var gapsElement))
        {
            return RankingParseResult.Fail("gaps_missing");
        }

        if (gapsElement.ValueKind != JsonValueKind.Array)
        {
            return RankingParseResult.Fail("gaps_not_string_list");
        }

        var gaps = new List<string>();
        foreach (var item in gapsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !TryGetString(item, out var gap))
            {
                return RankingParseResult.Fail("gaps_not_string_list");
            }

            gaps.Add(gap);
        }

        if (gaps.Count > MaxGaps)
        {
            return RankingParseResult.Fail("gaps_too_many");
        }

        if (gaps.Any(string.IsNullOrWhiteSpace))
        {
            return RankingParseResult.Fail("gap_blank");
        }

        if (gaps.Any(gap => gap.Length > MaxGapLength))
        {
            return RankingParseResult.Fail("gap_too_long");
        }

        return new RankingParseResult(new RankingAnswer((int)score, reason, gaps), null);
    }

    /// <summary>A string value that can't be decoded (a lone surrogate escape) counts as not a string.</summary>
    private static bool TryGetString(JsonElement element, out string value)
    {
        try
        {
            value = element.GetString() ?? string.Empty;
            return true;
        }
        catch (InvalidOperationException)
        {
            value = string.Empty;
            return false;
        }
    }

    /// <summary>True when a line between the first and last non-blank line is blank: more than one paragraph.</summary>
    private static bool HasBlankLine(string reason)
    {
        var lines = reason.Trim().Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        return lines.Any(string.IsNullOrWhiteSpace);
    }
}
