using JobRadar.Core.Deduplication;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;

namespace JobRadar.Core.Ranking;

/// <summary>One deal-breaker that rejected an offer: its kind and its 0-based index in the profile's list.</summary>
public readonly record struct HardFilterRejection(DealBreakerKind Kind, int RuleIndex);

/// <summary>The outcome of the hard filter for one offer.</summary>
public sealed record HardFilterResult(bool Passed, IReadOnlyList<HardFilterRejection> Rejections);

/// <summary>
/// Applies a profile's deal-breakers to one normalized offer, before any LLM scoring. A pure function: no I/O,
/// logging or spans. The rules are documented in docs/PROFILE.md, "Applying deal-breakers".
/// </summary>
public static class HardFilter
{
    /// <summary>Returns whether the offer passed and every rule that rejected it, in profile order.</summary>
    public static HardFilterResult Evaluate(Offer offer, IReadOnlyList<DealBreaker> dealBreakers)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(dealBreakers);

        var contractTypes = Normalize(offer.ContractTypes.Concat(offer.SalaryRanges.Select(range => range.ContractType)));
        var locations = Normalize(offer.Locations);
        var requiredSkills = Normalize(offer.RequiredSkills);
        var allContractTypesExcluded = AllExcluded(contractTypes, dealBreakers, DealBreakerKind.ContractType);
        var allLocationsExcluded = AllExcluded(locations, dealBreakers, DealBreakerKind.Location);

        var rejections = new List<HardFilterRejection>();
        for (var index = 0; index < dealBreakers.Count; index++)
        {
            var rule = dealBreakers[index];
            var rejects = rule.Kind switch
            {
                DealBreakerKind.Company => MatchesAny(rule, Single(offer.Company)),
                DealBreakerKind.Seniority => MatchesAny(rule, Single(offer.Seniority)),
                DealBreakerKind.WorkMode => MatchesAny(rule, WorkModes(offer.WorkMode), WorkModeKey),
                DealBreakerKind.Skill => MatchesAny(rule, requiredSkills),
                DealBreakerKind.ContractType => allContractTypesExcluded && MatchesAny(rule, contractTypes),
                DealBreakerKind.Location => allLocationsExcluded && MatchesAny(rule, locations),
                DealBreakerKind.SalaryBelow => rule.SalaryFloor is { } floor && IsBelowFloor(offer.SalaryRanges, floor),
                _ => false,
            };
            if (rejects)
            {
                rejections.Add(new HardFilterRejection(rule.Kind, index));
            }
        }

        return new HardFilterResult(rejections.Count == 0, rejections);
    }

    /// <summary>True when the offer has values of this kind and every one is excluded by some bullet of the kind.</summary>
    private static bool AllExcluded(HashSet<string> offerValues, IReadOnlyList<DealBreaker> dealBreakers, DealBreakerKind kind)
    {
        if (offerValues.Count == 0)
        {
            return false;
        }

        var excluded = Normalize(dealBreakers.Where(rule => rule.Kind == kind).SelectMany(rule => rule.Values));
        return offerValues.IsSubsetOf(excluded);
    }

    private static bool MatchesAny(DealBreaker rule, HashSet<string> offerValues) => MatchesAny(rule, offerValues, Key);

    private static bool MatchesAny(DealBreaker rule, HashSet<string> offerValues, Func<string, string> key) =>
        offerValues.Count > 0 && rule.Values.Any(value => offerValues.Contains(key(value)));

    /// <summary>
    /// Only ranges in the floor's currency and period count. Rejects when at least one counts and every upper amount
    /// (Max, or Min when Max is unknown) is below the floor; a missing or non-comparable salary passes.
    /// </summary>
    private static bool IsBelowFloor(IEnumerable<SalaryRange> ranges, SalaryFloor floor)
    {
        var comparable = ranges
            .Where(range => range.Period == floor.Period
                && string.Equals(range.Currency, floor.Currency, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return comparable.Count > 0 && comparable.All(range => (range.Max ?? range.Min) < floor.Amount);
    }

    private static HashSet<string> Single(string? value) => value is null ? [] : Normalize([value]);

    private static HashSet<string> Normalize(IEnumerable<string> values) =>
        values.Select(Key).Where(key => key.Length > 0).ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> WorkModes(string? workMode) =>
        workMode is null ? [] : [WorkModeKey(workMode)];

    /// <summary>Equality ignores case, diacritics and extra whitespace (Kraków = krakow); no substring matching.</summary>
    private static string Key(string value) => ExactDedupKeys.NormalizeText(value);

    /// <summary>Like <see cref="Key"/>, and the profile spellings on-site and onsite mean the extraction value office.</summary>
    private static string WorkModeKey(string value)
    {
        var key = Key(value);
        return key is "on-site" or "onsite" ? "office" : key;
    }
}
