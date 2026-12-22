namespace JobRadar.Core.Storage;

/// <summary>One composed digest: when, for which profile version, and how many offers it listed.</summary>
public sealed class Digest
{
    /// <summary>Creates a digest record composed at <paramref name="composedAt"/> (UTC) for <paramref name="profileVersion"/>.</summary>
    public Digest(DateTimeOffset composedAt, string profileVersion)
    {
        if (composedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The composition time must be in UTC.", nameof(composedAt));
        }

        if (profileVersion is not { Length: 64 } || !profileVersion.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            throw new ArgumentException("The profile version must be a lowercase SHA-256 hex string.", nameof(profileVersion));
        }

        ComposedAt = composedAt;
        ProfileVersion = profileVersion;
    }

    /// <summary>The database key.</summary>
    public long Id { get; private set; }

    /// <summary>When the digest was composed, in UTC.</summary>
    public DateTimeOffset ComposedAt { get; private set; }

    /// <summary>The profile version (SHA-256 of the profile file) whose scores the digest used.</summary>
    public string ProfileVersion { get; private set; }

    /// <summary>How many offers the digest lists; equals the number of <see cref="Items"/>.</summary>
    public int OfferCount { get; private set; }

    /// <summary>The listed offers, in digest order.</summary>
    public IList<DigestItem> Items { get; private init; } = [];

    /// <summary>
    /// Appends <paramref name="offerId"/> with <paramref name="score"/> and what it shows (<paramref name="snapshot"/>)
    /// at the next position (from 1), with optional criteria marks as JSON text.
    /// </summary>
    public DigestItem Add(long offerId, int score, DigestItemSnapshot snapshot, string? criteriaMarks = null)
    {
        var item = new DigestItem(offerId, Items.Count + 1, score, snapshot, criteriaMarks);
        Items.Add(item);
        OfferCount = Items.Count;
        return item;
    }
}
