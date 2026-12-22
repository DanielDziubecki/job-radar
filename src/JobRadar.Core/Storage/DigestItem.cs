using System.Text.Json;
using System.Text.Json.Serialization;

namespace JobRadar.Core.Storage;

/// <summary>One salary range as a digest item recorded it: amounts exact, <see cref="Max"/> null when open-ended.</summary>
public sealed record DigestSalarySnapshot(string ContractType, decimal Min, decimal? Max, string Currency, SalaryPeriod Period)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>The snapshot of <paramref name="range"/>.</summary>
    public static DigestSalarySnapshot Of(SalaryRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        return new DigestSalarySnapshot(range.ContractType, range.Min, range.Max, range.Currency, range.Period);
    }

    /// <summary>The ranges as the <c>salary_ranges</c> JSON array, in order, with amounts as JSON numbers.</summary>
    public static string ToJson(IEnumerable<DigestSalarySnapshot> ranges) => JsonSerializer.Serialize(ranges.ToList(), Json);

    /// <summary>The ranges a <c>salary_ranges</c> JSON array holds, in order.</summary>
    public static IReadOnlyList<DigestSalarySnapshot> FromJson(string json) =>
        JsonSerializer.Deserialize<List<DigestSalarySnapshot>>(json, Json) ?? [];
}

/// <summary>What a digest item showed when it was published: the offer's fields and the score's reason and gaps.</summary>
public sealed record DigestItemSnapshot(
    string Title,
    string? Company,
    string Url,
    IReadOnlyList<DigestSalarySnapshot> SalaryRanges,
    string Reason,
    IReadOnlyList<string> Gaps);

/// <summary>
/// One offer listed in a digest, at its 1-based position, with the score it was listed by and the snapshot of what it
/// showed. The snapshot is set only at construction and never changes, so re-extracting or rescoring the offer later
/// does not change what the digest said. Items recorded before the snapshot columns existed have a null
/// <see cref="Title"/> and no snapshot.
/// </summary>
public sealed class DigestItem
{
    /// <summary>
    /// Creates the item; <paramref name="position"/> starts at 1. <paramref name="criteriaMarks"/> is null or valid
    /// JSON text (the criteria marked 'uncertain' or 'not checked').
    /// </summary>
    public DigestItem(long offerId, int position, int score, DigestItemSnapshot snapshot, string? criteriaMarks = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position, 1);
        ArgumentNullException.ThrowIfNull(snapshot);
        OfferSource.ValidateJson(criteriaMarks, nameof(criteriaMarks));
        OfferId = offerId;
        Position = position;
        Score = score;
        Title = snapshot.Title;
        Company = snapshot.Company;
        Url = snapshot.Url;
        SalaryRanges = DigestSalarySnapshot.ToJson(snapshot.SalaryRanges);
        Reason = snapshot.Reason;
        Gaps = snapshot.Gaps.ToList();
        CriteriaMarks = criteriaMarks;
    }

    // For EF Core: rows are read back as stored, including pre-snapshot rows.
    private DigestItem()
    {
    }

    /// <summary>The database key; the feedback tokens carry it.</summary>
    public long Id { get; private set; }

    /// <summary>The digest this item belongs to.</summary>
    public long DigestId { get; private set; }

    /// <summary>The listed offer.</summary>
    public long OfferId { get; private set; }

    /// <summary>The item's place in the digest, from 1.</summary>
    public int Position { get; private set; }

    /// <summary>The score the offer was listed with.</summary>
    public int Score { get; private set; }

    /// <summary>The offer's title when published; null for a pre-snapshot item.</summary>
    public string? Title { get; private set; }

    /// <summary>The offer's company when published (null when not given, or for a pre-snapshot item).</summary>
    public string? Company { get; private set; }

    /// <summary>The offer's URL when published; null for a pre-snapshot item.</summary>
    public string? Url { get; private set; }

    /// <summary>The salary ranges when published, as a JSON array (<see cref="DigestSalarySnapshot.ToJson"/>).</summary>
    public string? SalaryRanges { get; private set; }

    /// <summary>The score's reason when published.</summary>
    public string? Reason { get; private set; }

    /// <summary>The score's gaps when published, in order.</summary>
    public IList<string>? Gaps { get; private set; }

    /// <summary>The criteria marks when published, as opaque JSON text; null when the item has none.</summary>
    public string? CriteriaMarks { get; private set; }
}
