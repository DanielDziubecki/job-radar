using System.Globalization;
using System.Text.Json;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;

namespace JobRadar.Core.Extraction;

/// <summary>One salary range of a validated extraction answer.</summary>
public sealed record ExtractedSalaryRange(string ContractType, decimal Min, decimal? Max, string Currency, SalaryPeriod Period);

/// <summary>A validated extraction answer: every value already satisfies the storage rules.</summary>
public sealed record ExtractedOffer(
    string Title,
    string Url,
    string? Company,
    string? Seniority,
    IReadOnlyList<string> ContractTypes,
    IReadOnlyList<ExtractedSalaryRange> SalaryRanges,
    string? WorkMode,
    IReadOnlyList<string> Locations,
    IReadOnlyList<string> RequiredSkills,
    IReadOnlyList<string> NiceToHaveSkills,
    DateOnly? PostedDate)
{
    /// <summary>A new <see cref="Offer"/> for <paramref name="rawOfferId"/> with these fields and salary ranges.</summary>
    public Offer ToOffer(long rawOfferId)
    {
        var offer = new Offer(Title, Url, rawOfferId);
        offer.ReplaceExtractedFields(Title, Url, Company, Seniority, ContractTypes, CreateRanges(), WorkMode, Locations, RequiredSkills, NiceToHaveSkills, PostedDate);
        return offer;
    }

    /// <summary>New salary range entities for this answer, in answer order.</summary>
    public IReadOnlyList<SalaryRange> CreateRanges() =>
        SalaryRanges.Select(r => new SalaryRange(r.ContractType, r.Min, r.Max, r.Currency, r.Period)).ToList();
}

/// <summary>The outcome of <see cref="ExtractedOfferParser.Parse"/>: a valid offer, or a fixed failure reason code.</summary>
public sealed record ExtractionParseResult(ExtractedOffer? Offer, string? FailureReason)
{
    internal static ExtractionParseResult Fail(string reason) => new(null, reason);
}

/// <summary>
/// Parses and validates the extraction model's answer. Never throws on model output: every problem gives a
/// fixed failure reason code (never any text from the answer or the payload), checked before any entity
/// constructor that would throw is called.
/// </summary>
public static class ExtractedOfferParser
{
    /// <summary>The longest contract type the storage accepts.</summary>
    public const int MaxContractTypeLength = 50;

    private static readonly string[] Seniorities = ["intern", "junior", "mid", "senior", "lead", "principal"];
    private static readonly string[] WorkModes = ["remote", "hybrid", "office"];
    private static readonly Dictionary<string, SalaryPeriod> Periods = new(StringComparer.Ordinal)
    {
        ["hour"] = SalaryPeriod.Hour,
        ["day"] = SalaryPeriod.Day,
        ["month"] = SalaryPeriod.Month,
        ["year"] = SalaryPeriod.Year,
    };

    /// <summary>The JSON schema the model must answer with, sent as the response format.</summary>
    public static ChatResponseFormat ResponseFormat { get; } = ChatResponseFormat.ForJsonSchema(
        JsonDocument.Parse(SchemaJson).RootElement.Clone(),
        "extracted_offer",
        "The typed record of one job offer.");

    /// <summary>Parses <paramref name="answer"/> and validates it against <paramref name="payload"/>.</summary>
    public static ExtractionParseResult Parse(string? answer, string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (string.IsNullOrWhiteSpace(answer))
        {
            return ExtractionParseResult.Fail("answer_empty");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            return ExtractionParseResult.Fail("answer_not_json");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ExtractionParseResult.Fail("answer_not_object");
            }

            // A property lookup unescapes member names, so an undecodable one would throw inside Validate.
            if (!PropertyNamesDecodable(root))
            {
                return ExtractionParseResult.Fail("answer_property_name_not_decodable");
            }

            return Validate(root, payload);
        }
    }

    private static ExtractionParseResult Validate(JsonElement root, string payload)
    {
        if (RequiredString(root, "title", out var title) is { } titleFailure)
        {
            return ExtractionParseResult.Fail(titleFailure);
        }

        if (RequiredString(root, "url", out var url) is { } urlFailure)
        {
            return ExtractionParseResult.Fail(urlFailure);
        }

        if (OptionalString(root, "company", out var company) is { } companyFailure)
        {
            return ExtractionParseResult.Fail(companyFailure);
        }

        // The company is free text without a value rule: a blank one is stored as unknown.
        company = string.IsNullOrWhiteSpace(company) ? null : company;

        if (OptionalString(root, "seniority", out var seniority) is { } seniorityFailure)
        {
            return ExtractionParseResult.Fail(seniorityFailure);
        }

        if (OptionalString(root, "workMode", out var workMode) is { } workModeFailure)
        {
            return ExtractionParseResult.Fail(workModeFailure);
        }

        if (OptionalString(root, "postedDate", out var postedDateText) is { } postedDateFailure)
        {
            return ExtractionParseResult.Fail(postedDateFailure);
        }

        if (StringList(root, "contractTypes", out var contractTypes) is { } contractTypesFailure)
        {
            return ExtractionParseResult.Fail(contractTypesFailure);
        }

        if (StringList(root, "locations", out var locations) is { } locationsFailure)
        {
            return ExtractionParseResult.Fail(locationsFailure);
        }

        if (StringList(root, "requiredSkills", out var requiredSkills) is { } requiredFailure)
        {
            return ExtractionParseResult.Fail(requiredFailure);
        }

        if (StringList(root, "niceToHaveSkills", out var niceToHaveSkills) is { } niceFailure)
        {
            return ExtractionParseResult.Fail(niceFailure);
        }

        if (Ranges(root, out var ranges) is { } rangesFailure)
        {
            return ExtractionParseResult.Fail(rangesFailure);
        }

        // On Unix "/path" parses as an absolute file URI, so the scheme check rejects it too.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return ExtractionParseResult.Fail("url_not_absolute_http");
        }

        if (!payload.Contains(url, StringComparison.Ordinal))
        {
            return ExtractionParseResult.Fail("url_not_in_payload");
        }

        if (seniority is not null && !Seniorities.Contains(seniority, StringComparer.Ordinal))
        {
            return ExtractionParseResult.Fail("seniority_unknown");
        }

        if (workMode is not null && !WorkModes.Contains(workMode, StringComparer.Ordinal))
        {
            return ExtractionParseResult.Fail("work_mode_unknown");
        }

        DateOnly? postedDate = null;
        if (postedDateText is not null)
        {
            if (!DateOnly.TryParseExact(postedDateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return ExtractionParseResult.Fail("posted_date_invalid");
            }

            postedDate = date;
        }

        var (normalizedTypes, normalizedRanges) = ContractNames.NormalizeOffer(contractTypes, ranges);
        return new ExtractionParseResult(
            new ExtractedOffer(title, url, company, seniority, normalizedTypes, normalizedRanges, workMode, locations, requiredSkills, niceToHaveSkills, postedDate),
            null);
    }

    private static string? RequiredString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return $"{Snake(name)}_missing";
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return $"{Snake(name)}_not_string";
        }

        if (!TryDecode(element, out var text))
        {
            return $"{Snake(name)}_not_decodable";
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return $"{Snake(name)}_blank";
        }

        if (text.Contains('\0', StringComparison.Ordinal))
        {
            return $"{Snake(name)}_contains_nul";
        }

        value = text;
        return null;
    }

    private static string? OptionalString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return $"{Snake(name)}_not_string";
        }

        if (!TryDecode(element, out var text))
        {
            return $"{Snake(name)}_not_decodable";
        }

        if (text.Contains('\0', StringComparison.Ordinal))
        {
            return $"{Snake(name)}_contains_nul";
        }

        // A blank string is not null: it is kept so the enum and date rules reject it.
        value = text;
        return null;
    }

    private static string? StringList(JsonElement root, string name, out List<string> values)
    {
        values = [];
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return $"{Snake(name)}_missing";
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            return $"{Snake(name)}_not_array";
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return $"{Snake(name)}_item_not_string";
            }

            if (!TryDecode(item, out var text))
            {
                return $"{Snake(name)}_item_not_decodable";
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return $"{Snake(name)}_item_blank";
            }

            if (text.Contains('\0', StringComparison.Ordinal))
            {
                return $"{Snake(name)}_item_contains_nul";
            }

            values.Add(text);
        }

        return null;
    }

    private static string? Ranges(JsonElement root, out List<ExtractedSalaryRange> ranges)
    {
        ranges = [];
        if (!root.TryGetProperty("salaryRanges", out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return "salary_ranges_missing";
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            return "salary_ranges_not_array";
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return "salary_range_not_object";
            }

            if (Range(item, out var range) is { } failure)
            {
                return failure;
            }

            if (range is not null)
            {
                ranges.Add(range);
            }
        }

        return null;
    }

    private static string? Range(JsonElement item, out ExtractedSalaryRange? range)
    {
        range = null;
        if (RequiredString(item, "contractType", out var contractType) is { } contractTypeFailure)
        {
            return "salary_range_" + contractTypeFailure;
        }

        if (RequiredString(item, "currency", out var currency) is { } currencyFailure)
        {
            return "salary_range_" + currencyFailure;
        }

        if (RequiredString(item, "period", out var periodText) is { } periodFailure)
        {
            return "salary_range_" + periodFailure;
        }

        var trimmed = contractType.Trim();
        if (trimmed.Length > MaxContractTypeLength)
        {
            return "salary_range_contract_type_too_long";
        }

        if (!IsCurrencyCode(currency))
        {
            return "salary_range_currency_invalid";
        }

        if (!Periods.TryGetValue(periodText, out var period))
        {
            return "salary_range_period_unknown";
        }

        if (!item.TryGetProperty("min", out var minElement) || minElement.ValueKind == JsonValueKind.Null)
        {
            return "salary_range_min_missing";
        }

        if (minElement.ValueKind != JsonValueKind.Number || !minElement.TryGetDecimal(out var min))
        {
            return "salary_range_min_not_number";
        }

        if (min < 0)
        {
            return "salary_range_min_negative";
        }

        decimal? max = null;
        if (item.TryGetProperty("max", out var maxElement) && maxElement.ValueKind != JsonValueKind.Null)
        {
            if (maxElement.ValueKind != JsonValueKind.Number || !maxElement.TryGetDecimal(out var maxValue))
            {
                return "salary_range_max_not_number";
            }

            if (maxValue < min)
            {
                return "salary_range_max_below_min";
            }

            max = maxValue;
        }

        range = new ExtractedSalaryRange(trimmed, min, max, currency, period);
        return null;
    }

    /// <summary>
    /// Decodes a JSON string. Valid JSON can still hold an escape that is no valid UTF-16 text (an unpaired
    /// surrogate such as <c>\uD800</c>); <see cref="JsonElement.GetString"/> throws on it, so that is a failure here.
    /// </summary>
    private static bool TryDecode(JsonElement element, out string text)
    {
        try
        {
            text = element.GetString() ?? string.Empty;
            return true;
        }
        catch (InvalidOperationException)
        {
            text = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// True when every member name in <paramref name="element"/> and below is valid UTF-16 text. Valid JSON can
    /// escape an unpaired surrogate in a name (<c>\uD800</c>), and reading or matching that name throws.
    /// </summary>
    private static bool PropertyNamesDecodable(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    try
                    {
                        _ = property.Name;
                    }
                    catch (InvalidOperationException)
                    {
                        return false;
                    }

                    if (!PropertyNamesDecodable(property.Value))
                    {
                        return false;
                    }
                }

                return true;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (!PropertyNamesDecodable(item))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return true;
        }
    }

    /// <summary>Exactly three ASCII capital letters; unlike a <c>$</c>-anchored regex, no trailing newline passes.</summary>
    private static bool IsCurrencyCode(string currency) =>
        currency.Length == 3 && currency.All(char.IsAsciiLetterUpper);

    private static string Snake(string name) => name switch
    {
        "workMode" => "work_mode",
        "postedDate" => "posted_date",
        "contractTypes" => "contract_types",
        "requiredSkills" => "required_skills",
        "niceToHaveSkills" => "nice_to_have_skills",
        "contractType" => "contract_type",
        _ => name,
    };

    private const string SchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["title", "company", "seniority", "contractTypes", "salaryRanges", "workMode", "locations", "requiredSkills", "niceToHaveSkills", "postedDate", "url"],
          "properties": {
            "title": { "type": "string" },
            "company": { "type": ["string", "null"] },
            "seniority": { "type": ["string", "null"], "enum": ["intern", "junior", "mid", "senior", "lead", "principal", null] },
            "contractTypes": { "type": "array", "items": { "type": "string" } },
            "salaryRanges": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["contractType", "min", "max", "currency", "period"],
                "properties": {
                  "contractType": { "type": "string" },
                  "min": { "type": "number" },
                  "max": { "type": ["number", "null"] },
                  "currency": { "type": "string" },
                  "period": { "type": "string", "enum": ["hour", "day", "month", "year"] }
                }
              }
            },
            "workMode": { "type": ["string", "null"], "enum": ["remote", "hybrid", "office", null] },
            "locations": { "type": "array", "items": { "type": "string" } },
            "requiredSkills": { "type": "array", "items": { "type": "string" } },
            "niceToHaveSkills": { "type": "array", "items": { "type": "string" } },
            "postedDate": { "type": ["string", "null"] },
            "url": { "type": "string" }
          }
        }
        """;
}
