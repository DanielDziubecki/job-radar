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

        var values = value.Split(',').Select(v => v.Trim()).ToList();
        if (values.Any(v => v.Length == 0))
        {
            throw new ProfileFormatException(DealBreakersSection, number, "deal-breaker has an empty value");
        }

        return new DealBreaker(kind, values.AsReadOnly(), null);
    }

    private static SalaryFloor ParseSalaryFloor(int number, string value)
    {
        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var slash = parts.Length == 2 ? parts[1].IndexOf('/', StringComparison.Ordinal) : -1;
        if (slash < 0)
        {
            throw new ProfileFormatException(DealBreakersSection, number, "salary-below is not '<amount> <CCY>/<period>'");
        }

        if (!decimal.TryParse(parts[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
        {
            throw new ProfileFormatException(DealBreakersSection, number, "salary-below amount is not a number of at least 0");
        }

        var currency = parts[1][..slash];
        if (currency.Length != 3 || !currency.All(char.IsAsciiLetter))
        {
            throw new ProfileFormatException(DealBreakersSection, number, "salary-below currency is not 3 ASCII letters");
        }

        if (!Periods.TryGetValue(parts[1][(slash + 1)..], out var period))
        {
            throw new ProfileFormatException(DealBreakersSection, number, "salary-below period is not hour, day, month or year");
        }

        return new SalaryFloor(amount, currency.ToUpperInvariant(), period);
    }
}
