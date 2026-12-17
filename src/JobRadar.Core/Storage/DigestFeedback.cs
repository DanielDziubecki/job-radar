using JobRadar.Core.Digest;

namespace JobRadar.Core.Storage;

/// <summary>The 👍/👎 rating of one digest item; one row per item, replaced by a later different vote.</summary>
public sealed class DigestFeedback
{
    /// <summary>Creates the rating of <paramref name="digestItemId"/>, recorded at <paramref name="recordedAt"/> (UTC).</summary>
    public DigestFeedback(long digestItemId, DigestVote vote, DateTimeOffset recordedAt)
    {
        if (!Enum.IsDefined(vote))
        {
            throw new ArgumentOutOfRangeException(nameof(vote));
        }

        if (recordedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The recording time must be in UTC.", nameof(recordedAt));
        }

        DigestItemId = digestItemId;
        Vote = vote;
        RecordedAt = recordedAt;
    }

    /// <summary>The rated <c>digest_items</c> row; also the key.</summary>
    public long DigestItemId { get; private set; }

    /// <summary>The current vote.</summary>
    public DigestVote Vote { get; private set; }

    /// <summary>When the current vote was first recorded, in UTC.</summary>
    public DateTimeOffset RecordedAt { get; private set; }
}
