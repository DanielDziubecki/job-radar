using System.Globalization;
using JobRadar.Core.Storage;

namespace JobRadar.Core.Profile;

/// <summary>
/// Parses <c>profile.md</c> text into a <see cref="Profile"/> (format: docs/PROFILE.md). Errors are
/// <see cref="ProfileFormatException"/>s that carry a section label, a line number and a fixed reason, never
/// any text from the file.
/// </summary>
public static class ProfileParser
{
    /// <summary>The label used for a level-2 heading that is not one of the four sections.</summary>
    public const string UnknownSectionHeading = "unknown section heading";

    /// <summary>The CV summary section label.</summary>
    public const string CvSummarySection = "CV summary";

    /// <summary>The must-haves section label.</summary>
    public const string MustHavesSection = "Must-haves";

    /// <summary>The deal-breakers section label.</summary>
    public const string DealBreakersSection = "Deal-breakers";

    /// <summary>The preferences section label.</summary>
    public const string PreferencesSection = "Preferences";

    /// <summary>The reason for an empty value between commas in a deal-breaker list.</summary>
    public const string EmptyValueReason = "deal-breaker has an empty value";

    /// <summary>The reason for a salary-below amount that is not an invariant decimal of at least 0.</summary>
    public const string SalaryAmountReason = "salary-below amount is not a number of at least 0";

    /// <summary>The reason for a salary-below currency that is not 3 ASCII letters.</summary>
    public const string SalaryCurrencyReason = "salary-below currency is not 3 ASCII letters";

    /// <summary>The reason for a salary-below period other than hour, day, month or year.</summary>
    public const string SalaryPeriodReason = "salary-below period is not hour, day, month or year";

    private static readonly string[] Sections = [CvSummarySection, MustHavesSection, DealBreakersSection, PreferencesSection];

    private static readonly Dictionary<string, DealBreakerKind> Keys = new(StringComparer.Ordinal)
    {
        ["company"] = DealBreakerKind.Company,
        ["seniority"] = DealBreakerKind.Seniority,
        ["contract-type"] = DealBreakerKind.ContractType,
        ["work-mode"] = DealBreakerKind.WorkMode,
        ["location"] = DealBreakerKind.Location,
        ["skill"] = DealBreakerKind.Skill,
        ["salary-below"] = DealBreakerKind.SalaryBelow,
    };

    private static readonly Dictionary<string, SalaryPeriod> Periods = new(StringComparer.Ordinal)
    {
        ["hour"] = SalaryPeriod.Hour,
        ["day"] = SalaryPeriod.Day,
        ["month"] = SalaryPeriod.Month,
        ["year"] = SalaryPeriod.Year,
    };

    /// <summary>Parses <paramref name="text"/>; throws <see cref="ProfileFormatException"/> when malformed.</summary>
    public static Profile Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        var bodies = new Dictionary<string, List<(int Number, string Line)>>(StringComparer.Ordinal);
        List<(int Number, string Line)>? current = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var number = i + 1;
            var line = lines[i].TrimEnd();
            if (line == "##" || line.StartsWith("## ", StringComparison.Ordinal))
            {
                var heading = line[2..].Trim();
                var section = Array.Find(Sections, s => string.Equals(s, heading, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ProfileFormatException(UnknownSectionHeading, number, "level-2 heading is not a known section");
                if (bodies.ContainsKey(section))
                {
                    throw new ProfileFormatException(section, number, "section appears more than once");
                }

                current = [];
                bodies[section] = current;
            }
            else
            {
                current?.Add((number, line));
            }
        }

        foreach (var section in Sections.Where(s => !bodies.ContainsKey(s)))
        {
            throw new ProfileFormatException(section, null, "section is missing");
        }

        var cvSummary = string.Join('\n', bodies[CvSummarySection].Select(l => l.Line)).Trim();
        if (cvSummary.Length == 0)
        {
            throw new ProfileFormatException(CvSummarySection, null, "section is blank");
        }

        var mustHaves = Bullets(MustHavesSection, bodies[MustHavesSection]).Select(b => b.Text).ToList().AsReadOnly();
        var dealBreakers = Bullets(DealBreakersSection, bodies[DealBreakersSection]).Select(ParseDealBreaker).ToList().AsReadOnly();
        var preferences = Bullets(PreferencesSection, bodies[PreferencesSection]).Select(b => b.Text).ToList().AsReadOnly();
        return new Profile(cvSummary, mustHaves, dealBreakers, preferences);
    }

    private static IEnumerable<(int Number, string Text)> Bullets(string section, List<(int Number, string Line)> body)
    {
        foreach (var (number, raw) in body)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line is "-" or "*")
            {
                throw new ProfileFormatException(section, number, "bullet is empty");
            }

            if (!line.StartsWith("- ", StringComparison.Ordinal) && !line.StartsWith("* ", StringComparison.Ordinal))
            {
                throw new ProfileFormatException(section, number, "line is not a '- ' or '* ' bullet");
            }

            yield return (number, line[2..].Trim());
        }
    }

    private static DealBreaker ParseDealBreaker((int Number, string Text) bullet)
    {
        var (number, text) = bullet;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            throw new ProfileFormatException(DealBreakersSection, number, "deal-breaker is not '<key>: <values>'");
        }

        if (!Keys.TryGetValue(text[..colon].Trim(), out var kind))
        {
            throw new ProfileFormatException(DealBreakersSection, number, "unknown deal-breaker key");
        }

        var value = text[(colon + 1)..].Trim();
        if (kind == DealBreakerKind.SalaryBelow)
        {
            return new DealBreaker(kind, [], ParseSalaryFloor(number, value));
        }

        if (!TryParseValues(value, out var values))
        {
            throw new ProfileFormatException(DealBreakersSection, number, EmptyValueReason);
        }

        return new DealBreaker(kind, values, null);
    }

    private static SalaryFloor ParseSalaryFloor(int number, string value)
    {
        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var slash = parts.Length == 2 ? parts[1].IndexOf('/', StringComparison.Ordinal) : -1;
        if (slash < 0)
        {
            throw new ProfileFormatException(DealBreakersSection, number, "salary-below is not '<amount> <CCY>/<period>'");
        }

        if (!TryParseAmount(parts[0], out var amount))
        {
            throw new ProfileFormatException(DealBreakersSection, number, SalaryAmountReason);
        }

        if (!TryParseCurrency(parts[1][..slash], out var currency))
        {
            throw new ProfileFormatException(DealBreakersSection, number, SalaryCurrencyReason);
        }

        if (!TryParsePeriod(parts[1][(slash + 1)..], out var period))
        {
            throw new ProfileFormatException(DealBreakersSection, number, SalaryPeriodReason);
        }

        return new SalaryFloor(amount, currency, period);
    }

    /// <summary>A deal-breaker value list: split on commas, each value trimmed, order kept; false when a value is empty.</summary>
    public static bool TryParseValues(string value, out IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(value);
        var parsed = value.Split(',').Select(v => v.Trim()).ToList();
        values = parsed.AsReadOnly();
        return parsed.TrueForAll(v => v.Length > 0);
    }

    /// <summary>A salary-below amount: an invariant decimal of at least 0 (digits and an optional decimal point).</summary>
    public static bool TryParseAmount(string value, out decimal amount) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);

    /// <summary>A salary-below currency: 3 ASCII letters, returned upper case.</summary>
    public static bool TryParseCurrency(string value, out string currency)
    {
        ArgumentNullException.ThrowIfNull(value);
        currency = value.ToUpperInvariant();
        return value.Length == 3 && value.All(char.IsAsciiLetter);
    }

    /// <summary>A salary-below period: exactly hour, day, month or year.</summary>
    public static bool TryParsePeriod(string value, out SalaryPeriod period) => Periods.TryGetValue(value, out period);

    /// <summary>The profile.md spelling of <paramref name="period"/>.</summary>
    public static string PeriodName(SalaryPeriod period) => Periods.Single(p => p.Value == period).Key;

    /// <summary>The profile.md key of <paramref name="kind"/> (company, ..., salary-below).</summary>
    public static string KeyOf(DealBreakerKind kind) => Keys.Single(k => k.Value == kind).Key;

    /// <summary>The kind of a profile.md key, or false when it is not one.</summary>
    public static bool TryParseKey(string key, out DealBreakerKind kind) => Keys.TryGetValue(key, out kind);
}
