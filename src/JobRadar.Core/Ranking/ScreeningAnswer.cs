using System.Text.Json;
using Microsoft.Extensions.AI;

namespace JobRadar.Core.Ranking;

/// <summary>The screening model's verdict: an obvious misfit, or an offer worth strong ranking.</summary>
public enum ScreeningFit
{
    /// <summary>An obvious misfit; the offer is stored as Rejected and never sent to the strong model.</summary>
    Reject,

    /// <summary>Not an obvious misfit; the offer goes on to strong ranking.</summary>
    Maybe,
}

/// <summary>The outcome of <see cref="ScreeningAnswerParser.Parse"/>: a verdict, or a fixed failure reason code.</summary>
public sealed record ScreeningParseResult(ScreeningFit? Fit, string? FailureReason)
{
    internal static ScreeningParseResult Fail(string reason) => new(null, reason);
}

/// <summary>
/// Parses and validates the screening model's answer. Never throws on model output: every problem gives a fixed
/// failure reason code, never any text from the answer, the profile or the offer.
/// </summary>
public static class ScreeningAnswerParser
{
    private const string SchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["fit"],
          "properties": {
            "fit": { "type": "string", "enum": ["reject", "maybe"] }
          }
        }
        """;

    /// <summary>The JSON schema the model must answer with, sent as the response format.</summary>
    public static ChatResponseFormat ResponseFormat { get; } = ChatResponseFormat.ForJsonSchema(
        JsonDocument.Parse(SchemaJson).RootElement.Clone(),
        "offer_screening",
        "Whether one job offer is an obvious misfit for one profile.");

    /// <summary>Parses and validates <paramref name="answer"/>.</summary>
    public static ScreeningParseResult Parse(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return ScreeningParseResult.Fail("answer_empty");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            return ScreeningParseResult.Fail("answer_not_json");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ScreeningParseResult.Fail("answer_not_object");
            }

            // Exactly one fit field and no other property (the schema forbids additional properties): a lookup
            // would silently pick one of conflicting duplicates, an extra field could smuggle a verdict past the
            // schema, and both property names and string values can hold undecodable escapes that throw when read.
            JsonElement fit = default;
            var fitCount = 0;
            foreach (var property in root.EnumerateObject())
            {
                string name;
                try
                {
                    name = property.Name;
                }
                catch (InvalidOperationException)
                {
                    return ScreeningParseResult.Fail("answer_property_name_not_decodable");
                }

                if (!string.Equals(name, "fit", StringComparison.Ordinal))
                {
                    return ScreeningParseResult.Fail("answer_extra_property");
                }

                fitCount++;
                fit = property.Value;
            }

            if (fitCount == 0)
            {
                return ScreeningParseResult.Fail("fit_missing");
            }

            if (fitCount > 1)
            {
                return ScreeningParseResult.Fail("fit_duplicate");
            }

            if (fit.ValueKind != JsonValueKind.String)
            {
                return ScreeningParseResult.Fail("fit_not_string");
            }

            string value;
            try
            {
                value = fit.GetString() ?? string.Empty;
            }
            catch (InvalidOperationException)
            {
                return ScreeningParseResult.Fail("fit_not_decodable");
            }

            return value switch
            {
                "reject" => new ScreeningParseResult(ScreeningFit.Reject, null),
                "maybe" => new ScreeningParseResult(ScreeningFit.Maybe, null),
                _ => ScreeningParseResult.Fail("fit_unknown"),
            };
        }
    }
}
