using JobRadar.Core.Deduplication;
using JobRadar.Core.Storage;

namespace JobRadar.Core.Ranking;

/// <summary>
/// The one definition of the offers ranking may score and the digest may list, shared by <see cref="RankingJob"/> and
/// <see cref="Digest.DigestComposer"/>: canonical offers (<see cref="DedupGroupQueries.CanonicalOffers"/>) whose dedup
/// group has no member in a published digest, whose raw offer has a Succeeded extraction for its current content hash.
/// There is no date cutoff: an offer without a posted date is a candidate. Score freshness, hard filters, score
/// selection and the top N stay with each stage.
/// </summary>
public static class PreScoreCandidates
{
    /// <summary>
    /// Canonical offers whose dedup group was never shown in a published digest. A <c>digests</c> row exists only once
    /// its composition committed (publication is the commit), so every <c>digest_items</c> row is a published listing.
    /// </summary>
    public static IQueryable<Offer> NeverShown(OfferDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return DedupGroupQueries.CanonicalOffers(context)
            .Where(offer => !context.DigestItems.Any(shown => context.Offers.Any(member =>
                member.Id == shown.OfferId && member.DedupGroupId == offer.DedupGroupId)));
    }

    /// <summary>The pre-score candidates: <see cref="NeverShown"/> offers extracted successfully for their current content.</summary>
    public static IQueryable<Offer> Of(OfferDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return NeverShown(context)
            .Where(offer => context.RawOffers.Any(raw => raw.Id == offer.RawOfferId
                && context.OfferExtractions.Any(e => e.RawOfferId == raw.Id
                    && e.Status == ExtractionStatus.Succeeded
                    && e.ContentHash == raw.ContentHash)));
    }
}
