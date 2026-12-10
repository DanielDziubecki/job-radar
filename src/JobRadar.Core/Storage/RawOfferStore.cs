using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Storage;

/// <summary>The outcome of <see cref="RawOfferStore.AddAsync"/>.</summary>
public enum RawOfferAddResult
{
    /// <summary>A new row was stored.</summary>
    Inserted,

    /// <summary>A row with the same (source, external id) existed; it was kept unchanged.</summary>
    AlreadyExisted,
}

/// <summary>Stores raw offers; adding an existing (source, external id) is a no-op that keeps the first row.</summary>
public sealed class RawOfferStore(OfferDbContext context)
{
    /// <summary>Inserts the offer unless its (source, external id) is already stored. On insert, sets its <see cref="RawOffer.Id"/>.</summary>
    public async Task<RawOfferAddResult> AddAsync(RawOffer offer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var ids = await context.Database.SqlQuery<long>($"""
            INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash)
            VALUES ({offer.Source}, {offer.ExternalId}, {offer.FetchedAt}, {offer.Payload}, {offer.ContentHash})
            ON CONFLICT (source, external_id) DO NOTHING
            RETURNING id AS "Value"
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return RawOfferAddResult.AlreadyExisted;
        }

        offer.Id = ids[0];
        return RawOfferAddResult.Inserted;
    }
}
