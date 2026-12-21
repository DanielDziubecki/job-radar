using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Digest;

/// <summary>What rating an item did.</summary>
public enum DigestRatingOutcome
{
    /// <summary>The vote is the item's stored rating now.</summary>
    Rated = 1,

    /// <summary>No <c>digest_items</c> row has the id; nothing was stored.</summary>
    UnknownItem = 2,
}

/// <summary>The outcome, and for <see cref="DigestRatingOutcome.Rated"/> the rated item's digest and position (for the redirect).</summary>
public sealed record DigestRatingResult(DigestRatingOutcome Outcome, long DigestId, int Position)
{
    /// <summary>The result for an id with no item.</summary>
    public static DigestRatingResult Unknown { get; } = new(DigestRatingOutcome.UnknownItem, 0, 0);
}

/// <summary>The one write path of 👍/👎 ratings.</summary>
public interface IDigestFeedbackRecorder
{
    /// <summary>Stores <paramref name="vote"/> as item <paramref name="digestItemId"/>'s one rating, replacing a different one.</summary>
    Task<DigestRatingResult> RateAsync(long digestItemId, DigestVote vote, CancellationToken cancellationToken);
}

/// <summary>
/// Keeps one <c>digest_feedback</c> row per digest item with one upsert statement, so concurrent clicks never fail
/// on the key. A different vote replaces the stored one and its <c>recorded_at</c>; the same vote changes nothing.
/// The time comes from <see cref="TimeProvider"/>, cut to Postgres' microseconds. Logs nothing. Ratings are not
/// gated by the private-data guard (#67): they are stored in every environment, so later work can reconcile them.
/// After a vote is committed, one best-effort Langfuse score goes out through <see cref="IFeedbackScoreSender"/>.
/// Every accepted 👍 (whether or not the stored vote changed) also queues one tailored CV version in the same
/// transaction (#176): when the private-data guard is open for this context and a CV is stored, one
/// <c>cv_versions</c> row for the offer and the CV's current upload, in Generating, with the CV's exact extracted text
/// as its snapshot; an existing row for that offer and upload is left unchanged. While the guard is closed it neither
/// reads the CV nor queues anything, and the rating behaves exactly as without a CV.
/// </summary>
public sealed class DigestFeedbackRecorder(OfferDbContext context, TimeProvider timeProvider, IFeedbackScoreSender scoreSender, PrivateDataGuard guard) : IDigestFeedbackRecorder
{
    /// <inheritdoc />
    public async Task<DigestRatingResult> RateAsync(long digestItemId, DigestVote vote, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(vote))
        {
            throw new ArgumentOutOfRangeException(nameof(vote));
        }

        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var recordedAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var voteName = vote.ToString();

        // The item row stays key-share locked from the lookup through the upsert, so a digest deleted meanwhile
        // either waits for the vote or, deleted first, makes the lookup find nothing: never a foreign-key failure.
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var items = await context.Database.SqlQuery<ItemRow>(
            $"""
            SELECT digest_id AS "DigestId", position AS "Position", offer_id AS "OfferId"
              FROM digest_items
             WHERE id = {digestItemId}
               FOR KEY SHARE
            """)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (items.Count == 0)
        {
            return DigestRatingResult.Unknown;
        }

        await context.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO digest_feedback (digest_item_id, vote, recorded_at)
            VALUES ({digestItemId}, {voteName}, {recordedAt})
            ON CONFLICT (digest_item_id) DO UPDATE
                SET vote = EXCLUDED.vote, recorded_at = EXCLUDED.recorded_at
                WHERE digest_feedback.vote IS DISTINCT FROM EXCLUDED.vote
            """,
            cancellationToken).ConfigureAwait(false);
        if (vote == DigestVote.Up && IsPrivateDataOpen())
        {
            // One statement reads the current CV and inserts its snapshot, so the version can never pair one upload's
            // id with another's text; the key makes repeats and concurrent first clicks a no-op, never an error.
            await context.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO cv_versions (offer_id, upload_id, status, source_text, attempts, queued_at)
                SELECT {items[0].OfferId}, upload_id, {nameof(CvVersionStatus.Generating)}, extracted_text, 0, {recordedAt}
                  FROM owner_cv
                 WHERE id = {OwnerCv.SingletonId}
                ON CONFLICT (offer_id, upload_id) DO NOTHING
                """,
                cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        // Best-effort: the vote is committed, so a Langfuse failure here never fails it (the sender swallows its own).
        await scoreSender.SendAsync(digestItemId, vote, items[0].OfferId, cancellationToken).ConfigureAwait(false);
        return new DigestRatingResult(DigestRatingOutcome.Rated, items[0].DigestId, items[0].Position);
    }

    /// <summary>
    /// The guard's <see cref="PrivateDataGuard.EnsureOpenFor"/> decision for this context, without throwing into the
    /// rating: a closed guard only skips the queueing.
    /// </summary>
    private bool IsPrivateDataOpen()
    {
        try
        {
            guard.EnsureOpenFor(context);
            return true;
        }
        catch (PrivateDataLockedException)
        {
            return false;
        }
    }

    private sealed record ItemRow(long DigestId, int Position, long OfferId);
}
