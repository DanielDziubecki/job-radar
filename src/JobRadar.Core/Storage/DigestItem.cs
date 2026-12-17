namespace JobRadar.Core.Storage;

/// <summary>One offer listed in a digest, at its 1-based position, with the score it was listed by.</summary>
public sealed class DigestItem
{
    /// <summary>Creates the item; <paramref name="position"/> starts at 1.</summary>
    public DigestItem(long offerId, int position, int score)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position, 1);
        OfferId = offerId;
        Position = position;
        Score = score;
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
}
