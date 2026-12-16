using JobRadar.Core.Storage;

namespace JobRadar.Core.Deduplication;

/// <summary>Queries over deduplication groups, for ranking and the digest.</summary>
public static class DedupGroupQueries
{
    /// <summary>
    /// One offer per non-null <c>dedup_group_id</c>: the member with the lowest <c>offers.id</c>. The canonical
    /// offer is derived, never stored, so it moves to the next-lowest member when the group loses its lowest one.
    /// </summary>
    public static IQueryable<Offer> CanonicalOffers(OfferDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Offers.Where(o => o.DedupGroupId != null
            && !context.Offers.Any(other => other.DedupGroupId == o.DedupGroupId && other.Id < o.Id));
    }
}
