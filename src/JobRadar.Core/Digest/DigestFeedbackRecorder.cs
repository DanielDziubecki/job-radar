using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Digest;

/// <summary>What recording a vote did.</summary>
public enum DigestFeedbackOutcome
{
    /// <summary>The vote is the item's stored rating now.</summary>
    Recorded = 1,

    /// <summary>No <c>digest_items</c> row has the token's id; nothing was stored.</summary>
    UnknownItem = 2,
}

/// <summary>The outcome, and for <see cref="DigestFeedbackOutcome.Recorded"/> the rated offer's title (public offer data).</summary>
public sealed record DigestFeedbackResult(DigestFeedbackOutcome Outcome, string? OfferTitle);

/// <summary>Records a verified 👍/👎 vote for a digest item.</summary>
public interface IDigestFeedbackRecorder
{
    /// <summary>Stores <paramref name="claims"/>' vote as the item's one rating, replacing a different one.</summary>
    Task<DigestFeedbackResult> RecordAsync(DigestLinkClaims claims, CancellationToken cancellationToken);
}

/// <summary>
/// Keeps one <c>digest_feedback</c> row per digest item with one upsert statement, so concurrent clicks never fail
/// on the key. A different vote replaces the stored one and its <c>recorded_at</c>; the same vote changes nothing.
/// The time comes from <see cref="TimeProvider"/>, cut to Postgres' microseconds. Logs nothing.
/// </summary>
public sealed class DigestFeedbackRecorder(OfferDbContext context, TimeProvider timeProvider) : IDigestFeedbackRecorder
{
    /// <inheritdoc />
    public async Task<DigestFeedbackResult> RecordAsync(DigestLinkClaims claims, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var title = await (
            from item in context.DigestItems
            join offer in context.Offers on item.OfferId equals offer.Id
            where item.Id == claims.DigestItemId
            select offer.Title)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (title is null)
        {
            return new DigestFeedbackResult(DigestFeedbackOutcome.UnknownItem, null);
        }

        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var recordedAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var vote = claims.Vote.ToString();
        await context.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO digest_feedback (digest_item_id, vote, recorded_at)
            VALUES ({claims.DigestItemId}, {vote}, {recordedAt})
            ON CONFLICT (digest_item_id) DO UPDATE
                SET vote = EXCLUDED.vote, recorded_at = EXCLUDED.recorded_at
                WHERE digest_feedback.vote IS DISTINCT FROM EXCLUDED.vote
            """,
            cancellationToken).ConfigureAwait(false);
        return new DigestFeedbackResult(DigestFeedbackOutcome.Recorded, title);
    }
}
