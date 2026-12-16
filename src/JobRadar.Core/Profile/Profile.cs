using JobRadar.Core.Storage;

namespace JobRadar.Core.Profile;

/// <summary>The four parts of a parsed <c>profile.md</c> (see docs/PROFILE.md).</summary>
public sealed record Profile(
    string CvSummary,
    IReadOnlyList<string> MustHaves,
    IReadOnlyList<DealBreaker> DealBreakers,
    IReadOnlyList<string> Preferences)
{
    /// <summary>Equal when every section holds equal items in the same order.</summary>
    public bool Equals(Profile? other) =>
        other is not null
        && string.Equals(CvSummary, other.CvSummary, StringComparison.Ordinal)
        && MustHaves.SequenceEqual(other.MustHaves, StringComparer.Ordinal)
        && DealBreakers.SequenceEqual(other.DealBreakers)
        && Preferences.SequenceEqual(other.Preferences, StringComparer.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(CvSummary, MustHaves.Count, DealBreakers.Count, Preferences.Count);
}

/// <summary>The key of a deal-breaker bullet.</summary>
public enum DealBreakerKind
{
    /// <summary><c>company</c>: offers from these companies are rejected.</summary>
    Company,

    /// <summary><c>seniority</c>: offers at these seniority levels are rejected.</summary>
    Seniority,

    /// <summary><c>contract-type</c>: offers whose every known contract type is excluded are rejected.</summary>
    ContractType,

    /// <summary><c>work-mode</c>: offers with these work modes are rejected.</summary>
    WorkMode,

    /// <summary><c>location</c>: offers whose every known location is excluded are rejected.</summary>
    Location,

    /// <summary><c>skill</c>: offers requiring these skills are rejected.</summary>
    Skill,

    /// <summary><c>salary-below</c>: offers paying below <see cref="DealBreaker.SalaryFloor"/> are rejected.</summary>
    SalaryBelow,
}

/// <summary>The salary floor of a <c>salary-below</c> deal-breaker.</summary>
public sealed record SalaryFloor(decimal Amount, string Currency, SalaryPeriod Period);

/// <summary>
/// One deal-breaker: a list-valued key with its values in file order, or <c>salary-below</c> with a
/// <see cref="SalaryFloor"/> and no values.
/// </summary>
public sealed record DealBreaker(DealBreakerKind Kind, IReadOnlyList<string> Values, SalaryFloor? SalaryFloor)
{
    /// <summary>Equal when kind, values (in order) and floor are equal.</summary>
    public bool Equals(DealBreaker? other) =>
        other is not null
        && Kind == other.Kind
        && Values.SequenceEqual(other.Values, StringComparer.Ordinal)
        && Equals(SalaryFloor, other.SalaryFloor);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Kind, Values.Count, SalaryFloor);
}
