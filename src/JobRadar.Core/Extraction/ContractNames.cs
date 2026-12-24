using JobRadar.Core.Deduplication;

namespace JobRadar.Core.Extraction;

/// <summary>
/// Turns the known long contract names an offer writes ("kontrakt B2B", "umowa o pracę", "employment contract")
/// into the short names <see cref="B2B"/> and <see cref="UoP"/>. Names match on the key of
/// <see cref="ExactDedupKeys.NormalizeText"/> (trimmed, case-folded, without diacritics, inner whitespace
/// collapsed), the same fold the hard filter compares with; there is no substring matching. Any other name stays
/// exactly as written. "Permanent" becomes <see cref="UoP"/> only when the same offer also names a UoP contract.
/// </summary>
public static class ContractNames
{
    /// <summary>The short name of a B2B contract.</summary>
    public const string B2B = "B2B";

    /// <summary>The short name of an employment contract (umowa o pracę).</summary>
    public const string UoP = "UoP";

    private const string PermanentKey = "permanent";

    private static readonly HashSet<string> B2BKeys = new(StringComparer.Ordinal)
    {
        "b2b", "kontrakt b2b", "b2b contract", "contract b2b", "umowa b2b",
    };

    private static readonly HashSet<string> UoPKeys = new(StringComparer.Ordinal)
    {
        "uop", "umowa o prace", "employment contract", "contract of employment",
    };

    /// <summary>
    /// The short name of <paramref name="name"/>, or <paramref name="name"/> itself when it is not a known name.
    /// <paramref name="offerNamesUoP"/> says whether the same offer names a UoP contract, which turns "Permanent" into UoP.
    /// </summary>
    public static string Normalize(string name, bool offerNamesUoP)
    {
        ArgumentNullException.ThrowIfNull(name);
        var key = ExactDedupKeys.NormalizeText(name);
        if (B2BKeys.Contains(key))
        {
            return B2B;
        }

        if (UoPKeys.Contains(key) || (offerNamesUoP && key == PermanentKey))
        {
            return UoP;
        }

        return name;
    }

    /// <summary>True when any of <paramref name="names"/> is a name of the UoP list.</summary>
    public static bool AnyNamesUoP(IEnumerable<string> names) =>
        names.Any(name => UoPKeys.Contains(ExactDedupKeys.NormalizeText(name)));

    /// <summary>
    /// Maps an offer's contract types and its salary ranges' contract names together. The contract types keep one
    /// entry per resulting name (ordinal), at the place of its first occurrence; the ranges keep their count and
    /// order, and only their contract name changes.
    /// </summary>
    public static (IReadOnlyList<string> ContractTypes, IReadOnlyList<ExtractedSalaryRange> SalaryRanges) NormalizeOffer(
        IReadOnlyList<string> contractTypes,
        IReadOnlyList<ExtractedSalaryRange> salaryRanges)
    {
        ArgumentNullException.ThrowIfNull(contractTypes);
        ArgumentNullException.ThrowIfNull(salaryRanges);
        var namesUoP = AnyNamesUoP(contractTypes.Concat(salaryRanges.Select(r => r.ContractType)));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var types = new List<string>(contractTypes.Count);
        foreach (var name in contractTypes)
        {
            var normalized = Normalize(name, namesUoP);
            if (seen.Add(normalized))
            {
                types.Add(normalized);
            }
        }

        var ranges = salaryRanges.Select(r => r with { ContractType = Normalize(r.ContractType, namesUoP) }).ToList();
        return (types, ranges);
    }
}
