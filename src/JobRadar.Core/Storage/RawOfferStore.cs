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

/// <summary>
/// Stores raw offers, one row per (source, external id). <see cref="AddAsync"/> keeps the first row;
/// <see cref="SaveAsync"/> replaces it when the content hash changed.
/// </summary>
public sealed class RawOfferStore(OfferDbContext context) : IRawOfferStore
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

    /// <summary>
    /// Inserts the offer; when its (source, external id) is already stored with another content hash,
    /// replaces that row's payload, content hash and fetch time (an update, the row keeps its id);
    /// with the same hash the row is left untouched. Sets <see cref="RawOffer.Id"/> unless unchanged.
    /// </summary>
    public async Task<RawOfferSaveResult> SaveAsync(RawOffer offer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var rows = await context.Database.SqlQuery<SavedRow>($"""
            INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash)
            VALUES ({offer.Source}, {offer.ExternalId}, {offer.FetchedAt}, {offer.Payload}, {offer.ContentHash})
            ON CONFLICT (source, external_id) DO UPDATE
                SET payload = EXCLUDED.payload, content_hash = EXCLUDED.content_hash, fetched_at = EXCLUDED.fetched_at
                WHERE raw_offers.content_hash <> EXCLUDED.content_hash
            RETURNING id AS "Id", (xmax = 0) AS "Inserted"
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return RawOfferSaveResult.Unchanged;
        }

        offer.Id = rows[0].Id;
        return rows[0].Inserted ? RawOfferSaveResult.Inserted : RawOfferSaveResult.Updated;
    }

    private sealed record SavedRow(long Id, bool Inserted);
}
