using System.Text.Json;

namespace JobRadar.Core.Grounding;

/// <summary>The part of the helper answer a claim belongs to.</summary>
public enum ClaimSection
{
    /// <summary>The fit summary for the chosen offer.</summary>
    Fit,

    /// <summary>A talking point for the application or interview.</summary>
    TalkingPoint,

    /// <summary>One sentence of the optional cover letter.</summary>
    CoverLetter,
}

/// <summary>One claim of the helper answer, with the chunks of the owner's material it cites.</summary>
public sealed record GroundedClaim(string Text, ClaimSection Section, IReadOnlyList<string> CitedChunkIds);

/// <summary>The helper model's answer: claims in answer order.</summary>
public sealed record HelperAnswer(IReadOnlyList<GroundedClaim> Claims);

/// <summary>The outcome of <see cref="HelperAnswerParser.Parse"/>: a valid answer, or a fixed failure reason code.</summary>
public sealed record HelperAnswerParseResult(HelperAnswer? Answer, string? FailureReason)
{
    internal static HelperAnswerParseResult Fail(string reason) => new(null, reason);
}

/// <summary>
/// Parses and validates the application helper model's answer. Never throws on model output: every problem gives
/// a fixed failure reason code, never any text from the answer or the owner's material.
/// </summary>
public static class HelperAnswerParser
{
    /// <summary>Parses and validates <paramref name="answer"/>.</summary>
    public static HelperAnswerParseResult Parse(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return HelperAnswerParseResult.Fail("answer_empty");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            return HelperAnswerParseResult.Fail("answer_not_json");
        }

        using (document)
        {
            return Validate(document.RootElement);
        }
    }

    private static HelperAnswerParseResult Validate(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return HelperAnswerParseResult.Fail("answer_not_object");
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
                return HelperAnswerParseResult.Fail("answer_property_name_not_decodable");
            }
        }

        if (!root.TryGetProperty("claims", out var claimsElement))
        {
            return HelperAnswerParseResult.Fail("claims_missing");
        }

        if (claimsElement.ValueKind != JsonValueKind.Array)
        {
            return HelperAnswerParseResult.Fail("claims_not_array");
        }

        var claims = new List<GroundedClaim>();
        foreach (var claimElement in claimsElement.EnumerateArray())
        {
            if (claimElement.ValueKind != JsonValueKind.Object)
            {
                return HelperAnswerParseResult.Fail("claim_not_object");
            }

            foreach (var property in claimElement.EnumerateObject())
            {
                try
                {
                    _ = property.Name;
                }
                catch (InvalidOperationException)
                {
                    return HelperAnswerParseResult.Fail("claim_property_name_not_decodable");
                }
            }

            if (!claimElement.TryGetProperty("text", out var textElement))
            {
                return HelperAnswerParseResult.Fail("claim_text_missing");
            }

            if (textElement.ValueKind != JsonValueKind.String || !TryGetString(textElement, out var text))
            {
                return HelperAnswerParseResult.Fail("claim_text_not_string");
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return HelperAnswerParseResult.Fail("claim_text_blank");
            }

            if (!claimElement.TryGetProperty("section", out var sectionElement))
            {
                return HelperAnswerParseResult.Fail("claim_section_missing");
            }

            if (sectionElement.ValueKind != JsonValueKind.String || !TryGetString(sectionElement, out var sectionName))
            {
                return HelperAnswerParseResult.Fail("claim_section_not_string");
            }

            if (!TryParseSection(sectionName, out var section))
            {
                return HelperAnswerParseResult.Fail("claim_section_unknown");
            }

            // A missing citations array parses as zero citations; the validator removes the claim as no_citation.
            var citations = new List<string>();
            if (claimElement.TryGetProperty("citations", out var citationsElement))
            {
                if (citationsElement.ValueKind != JsonValueKind.Array)
                {
                    return HelperAnswerParseResult.Fail("claim_citations_not_string_list");
                }

                foreach (var citationElement in citationsElement.EnumerateArray())
                {
                    if (citationElement.ValueKind != JsonValueKind.String || !TryGetString(citationElement, out var citation))
                    {
                        return HelperAnswerParseResult.Fail("claim_citations_not_string_list");
                    }

                    if (string.IsNullOrWhiteSpace(citation))
                    {
                        return HelperAnswerParseResult.Fail("claim_citation_blank");
                    }

                    citations.Add(citation);
                }
            }

            claims.Add(new GroundedClaim(text, section, citations));
        }

        return new HelperAnswerParseResult(new HelperAnswer(claims), null);
    }

    private static bool TryParseSection(string name, out ClaimSection section)
    {
        switch (name)
        {
            case "fit":
                section = ClaimSection.Fit;
                return true;
            case "talking_point":
                section = ClaimSection.TalkingPoint;
                return true;
            case "cover_letter":
                section = ClaimSection.CoverLetter;
                return true;
            default:
                section = default;
                return false;
        }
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
}
