using System.Text.Json;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;

namespace JobRadar.Core.Ranking;

/// <summary>
/// The outcome of a source's criteria for one offer: whether the source's salary floor rejects it, and the marks
/// the digest shows (<see cref="SourceCriteriaDecision.UncertainPrefix"/> plus a criterion's description, or
/// <see cref="SourceCriteriaDecision.NotChecked"/>), in criteria order.
/// </summary>
public sealed record SourceCriteriaResult(bool RejectedByFloor, IReadOnlyList<string> Marks)
{
    /// <summary>No criteria, so no decision: nothing rejects and nothing is marked.</summary>
    public static SourceCriteriaResult None { get; } = new(false, []);
}

/// <summary>
/// Applies the confirmed criteria of an offer's own source and its raw offer's stored check, in code, next to the
/// profile's <see cref="HardFilter"/>. A pure function: no I/O, logging or spans. The rules are in docs/PROFILE.md,
/// "Applying deal-breakers".
/// </summary>
public static class SourceCriteriaDecision
{
    /// <summary>The mark of an offer whose check did not run or could not judge it.</summary>
    public const string NotChecked = "not checked";

    /// <summary>The prefix of the mark of a criterion that was unclear or a low-probability 'fails'.</summary>
    public const string UncertainPrefix = "uncertain: ";

    private const decimal HoursPerDay = 8m;
    private const decimal HoursPerMonth = 160m;
    private const decimal MonthsPerYear = 12m;

    /// <summary>
    /// Like <see cref="Evaluate(IEnumerable{SalaryRange}, SourceCriteria?, CriteriaCheckOutcome?, string?)"/>, from the
    /// stored criteria JSON (<c>offer_sources.criteria</c>); null or unreadable criteria mean no decision.
    /// </summary>
    public static SourceCriteriaResult EvaluateStored(IEnumerable<SalaryRange> ranges, string? criteriaJson, CriteriaCheckOutcome? outcome, string? verdictsJson) =>
        Evaluate(ranges, ReadCriteria(criteriaJson), outcome, verdictsJson);

    /// <summary>
    /// The decision for an offer with <paramref name="ranges"/> from a source with <paramref name="criteria"/> (null or
    /// empty: no decision). A salary floor rejects when at least one range is in the floor's currency and every such
    /// range's upper amount (max, or min when unknown), converted to the floor's period (1 day = 8 hours, 1 month = 160
    /// hours, 1 year = 12 months), is below the floor. A missing check (<paramref name="outcome"/> null) or a
    /// <see cref="CriteriaCheckOutcome.NotChecked"/> one is marked <see cref="NotChecked"/>; otherwise every
    /// non-salary criterion whose verdict is unclear or fails is marked uncertain.
    /// </summary>
    public static SourceCriteriaResult Evaluate(IEnumerable<SalaryRange> ranges, SourceCriteria? criteria, CriteriaCheckOutcome? outcome, string? verdictsJson)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        if (criteria is null || criteria.Criteria.Count == 0)
        {
            return SourceCriteriaResult.None;
        }

        var list = ranges.ToList();
        var rejected = criteria.Criteria
            .Select(c => c.Salary)
            .OfType<SalaryFloor>()
            .Any(floor => IsBelowFloor(list, floor));

        if (outcome is null or CriteriaCheckOutcome.NotChecked)
        {
            return new SourceCriteriaResult(rejected, [NotChecked]);
        }

        var verdicts = ReadVerdicts(verdictsJson);
        var marks = criteria.Criteria
            .Where(c => c.Kind != SourceCriterionKind.SalaryFloor
                && verdicts.TryGetValue(c.Id, out var verdict)
                && verdict is "unclear" or "fails")
            .Select(c => UncertainPrefix + c.Description)
            .ToList();
        return new SourceCriteriaResult(rejected, marks);
    }

    private static bool IsBelowFloor(List<SalaryRange> ranges, SalaryFloor floor)
    {
        var comparable = ranges
            .Where(r => string.Equals(r.Currency, floor.Currency, StringComparison.OrdinalIgnoreCase))
            .Select(r => ToHours(r.Max ?? r.Min, r.Period))
            .ToList();
        var floorPerHour = ToHours(floor.Amount, floor.Period);
        return comparable.Count > 0 && comparable.All(amount => amount < floorPerHour);
    }

    private static decimal ToHours(decimal amount, SalaryPeriod period) => period switch
    {
        SalaryPeriod.Hour => amount,
        SalaryPeriod.Day => amount / HoursPerDay,
        SalaryPeriod.Month => amount / HoursPerMonth,
        SalaryPeriod.Year => amount / (MonthsPerYear * HoursPerMonth),
        _ => throw new ArgumentOutOfRangeException(nameof(period), "Unknown salary period."),
    };

    private static SourceCriteria? ReadCriteria(string? json)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return SourceCriteria.FromJson(json);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Criterion id → verdict (lower case) from the stored <c>verdicts</c> JSON; unreadable entries are skipped.</summary>
    private static Dictionary<string, string> ReadVerdicts(string? json)
    {
        var verdicts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (json is null)
        {
            return verdicts;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return verdicts;
            }

            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("criterion", out var id) && id.GetString() is { } criterion
                    && entry.TryGetProperty("verdict", out var verdict) && verdict.GetString() is { } value)
                {
                    verdicts[criterion] = value.ToLowerInvariant();
                }
            }
        }
        catch (JsonException)
        {
            return verdicts;
        }

        return verdicts;
    }
}
