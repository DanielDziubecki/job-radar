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

    /// <inheritdoc />
    public async Task<StoredRawOffer?> FindAsync(string source, string externalId, CancellationToken cancellationToken)
    {
        var rows = await context.Database.SqlQuery<StoredRawOffer>($"""
            SELECT id AS "Id", content_hash AS "ContentHash", (not_fully_read_since IS NOT NULL) AS "NotFullyRead"
            FROM raw_offers WHERE source = {source} AND external_id = {externalId}
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <inheritdoc />
    public async Task<RawOfferSaveResult> SaveListingAsync(RawOffer offer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var rows = await context.Database.SqlQuery<SavedRow>($"""
            INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash, not_fully_read_since)
            VALUES ({offer.Source}, {offer.ExternalId}, {offer.FetchedAt}, {offer.Payload}, {offer.ContentHash}, {offer.NotFullyReadSince})
            ON CONFLICT (source, external_id) DO UPDATE
                SET payload = EXCLUDED.payload, content_hash = EXCLUDED.content_hash, fetched_at = EXCLUDED.fetched_at,
                    not_fully_read_since = COALESCE(raw_offers.not_fully_read_since, EXCLUDED.not_fully_read_since)
                WHERE raw_offers.content_hash <> EXCLUDED.content_hash
            RETURNING id AS "Id", (xmax = 0) AS "Inserted"
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            offer.Id = (await FindAsync(offer.Source, offer.ExternalId, cancellationToken).ConfigureAwait(false))?.Id
                ?? throw new InvalidOperationException("The raw offer vanished while it was saved.");
            return RawOfferSaveResult.Unchanged;
        }

        offer.Id = rows[0].Id;
        return rows[0].Inserted ? RawOfferSaveResult.Inserted : RawOfferSaveResult.Updated;
    }

    /// <inheritdoc />
    public async Task UpgradeAsync(long id, string payload, string contentHash, DateTimeOffset fetchedAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        await context.Database.ExecuteSqlAsync($"""
            UPDATE raw_offers SET payload = {payload}, content_hash = {contentHash}, fetched_at = {fetchedAt}, not_fully_read_since = NULL
            WHERE id = {id}
            """, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ClearMarkerAsync(long id, CancellationToken cancellationToken) =>
        await context.Database.ExecuteSqlAsync($"UPDATE raw_offers SET not_fully_read_since = NULL WHERE id = {id}", cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<CriteriaCheckOutcome?> FindCheckAsync(long id, string contentHash, CancellationToken cancellationToken)
    {
        var check = await context.OfferCriteriaChecks.AsNoTracking()
            .SingleOrDefaultAsync(c => c.RawOfferId == id, cancellationToken).ConfigureAwait(false);
        return check is not null && check.ContentHash == contentHash ? check.Outcome : null;
    }

    /// <inheritdoc />
    public async Task SaveCheckAsync(OfferCriteriaCheck check, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(check);
        var row = await context.OfferCriteriaChecks.SingleOrDefaultAsync(c => c.RawOfferId == check.RawOfferId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            context.OfferCriteriaChecks.Add(check);
        }
        else
        {
            row.Record(check.ContentHash, check.Outcome, check.Verdicts, check.ReasonCode, check.CostUsd, check.CheckedAt);
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        context.ChangeTracker.Clear();
    }

    private sealed record SavedRow(long Id, bool Inserted);
}
