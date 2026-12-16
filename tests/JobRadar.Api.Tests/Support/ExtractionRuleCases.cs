using System.Text.Json.Nodes;

namespace JobRadar.Api.Tests.Support;

/// <summary>The rule cases of AC4: each one breaks exactly one validation rule of a valid answer.</summary>
public static class ExtractionRuleCases
{
    public static readonly string[] Names =
    [
        "blank title",
        "missing title",
        "url not in payload",
        "relative url",
        "currency zł",
        "lowercase currency",
        "max below min",
        "negative min",
        "unknown period",
        "unknown workMode",
        "unknown seniority",
        "contractType over 50 characters",
        "whitespace-only contractType",
        "range without min",
        "range without currency",
        "requiredSkills null",
        "missing locations",
        "blank skill",
        "string where a number is expected",
        "number where a string is expected",
        "postedDate not yyyy-MM-dd",
        "NUL in title",
        "NUL in a skill",
        "currency with a trailing newline",
        "blank seniority",
        "blank workMode",
        "blank postedDate",
        "unpaired surrogate in title",
        "unpaired surrogate in a skill",
        "unpaired surrogate in a property name",
        "unpaired surrogate in a salary range property name",
    ];

    /// <summary>
    /// Stands in for an unpaired UTF-16 surrogate escape: a JsonObject can't serialize one, so
    /// <see cref="ToAnswerJson"/> swaps it for the raw <c>\uD800</c> escape in the JSON text.
    /// </summary>
    private const string LoneSurrogatePlaceholder = "LONE-SURROGATE-PLACEHOLDER";

    // A member whose escaped name holds the surrogate is added last: property lookups compare names from
    // the last member backwards, so every lookup has to unescape it.

    /// <summary>The answer as the model's JSON text, with any surrogate placeholder turned into a raw escape.</summary>
    public static string ToAnswerJson(JsonObject answer) =>
        answer.ToJsonString().Replace(LoneSurrogatePlaceholder, "\\uD800", StringComparison.Ordinal);

    public static void Break(JsonObject answer, string rule)
    {
        var range = answer["salaryRanges"] is JsonArray { Count: > 0 } ranges && ranges[0] is JsonObject first
            ? first
            : throw new InvalidOperationException("The valid answer needs a salary range.");
        switch (rule)
        {
            case "blank title": answer["title"] = "   "; break;
            case "missing title": answer.Remove("title"); break;
            case "url not in payload": answer["url"] = "https://example.test/offers/other"; break;
            case "relative url": answer["url"] = "/offers/42"; break;
            case "currency zł": range["currency"] = "zł"; break;
            case "lowercase currency": range["currency"] = "pln"; break;
            case "max below min": range["max"] = 100; break;
            case "negative min": range["min"] = -1; break;
            case "unknown period": range["period"] = "week"; break;
            case "unknown workMode": answer["workMode"] = "anywhere"; break;
            case "unknown seniority": answer["seniority"] = "guru"; break;
            case "contractType over 50 characters": range["contractType"] = new string('c', 51); break;
            case "whitespace-only contractType": range["contractType"] = "  \t "; break;
            case "range without min": range.Remove("min"); break;
            case "range without currency": range.Remove("currency"); break;
            case "requiredSkills null": answer["requiredSkills"] = null; break;
            case "missing locations": answer.Remove("locations"); break;
            case "blank skill": answer["requiredSkills"] = new JsonArray("C#", " "); break;
            case "string where a number is expected": range["min"] = "180"; break;
            case "number where a string is expected": answer["company"] = 42; break;
            case "postedDate not yyyy-MM-dd": answer["postedDate"] = "01.12.2026"; break;
            case "NUL in title": answer["title"] = "Senior\0Engineer"; break;
            case "NUL in a skill": answer["requiredSkills"] = new JsonArray("C#", "Do\0cker"); break;
            case "currency with a trailing newline": range["currency"] = "PLN\n"; break;
            case "blank seniority": answer["seniority"] = " "; break;
            case "blank workMode": answer["workMode"] = ""; break;
            case "blank postedDate": answer["postedDate"] = "  "; break;
            case "unpaired surrogate in title": answer["title"] = "Senior " + LoneSurrogatePlaceholder + " Engineer"; break;
            case "unpaired surrogate in a skill": answer["requiredSkills"] = new JsonArray("C#", LoneSurrogatePlaceholder); break;
            case "unpaired surrogate in a property name": answer[LoneSurrogatePlaceholder] = "extra"; break;
            case "unpaired surrogate in a salary range property name": range[LoneSurrogatePlaceholder] = 1; break;
            default: throw new ArgumentOutOfRangeException(nameof(rule), rule, "Unknown rule case.");
        }
    }
}
