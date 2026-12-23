namespace JobRadar.Core.Storage;

/// <summary>The outcome of <see cref="IRawOfferStore.SaveAsync"/>.</summary>
public enum RawOfferSaveResult
{
    /// <summary>No row existed for the (source, external id); a new one was stored.</summary>
    Inserted,

    /// <summary>A row existed with another content hash; its payload, hash and fetch time were replaced.</summary>
    Updated,

    /// <summary>A row existed with the same content hash; it was left untouched.</summary>
    Unchanged,
}

/// <summary>
/// The stored state of one raw offer: its id, content hash and whether it is marked not fully read (#271).
/// </summary>
public sealed record StoredRawOffer(long Id, string ContentHash, bool NotFullyRead);

/// <summary>Stores raw offers idempotently, one row per (source, external id).</summary>
public interface IRawOfferStore
{
    /// <summary>Inserts the offer, updates the existing row when its content hash differs, or leaves it unchanged.</summary>
    Task<RawOfferSaveResult> SaveAsync(RawOffer offer, CancellationToken cancellationToken);

    /// <summary>The stored state of (source, external id), or null when it isn't stored.</summary>
    Task<StoredRawOffer?> FindAsync(string source, string externalId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a listing payload as <see cref="SaveAsync"/> does, with <see cref="RawOffer.NotFullyReadSince"/> stored on
    /// insert and on an update (a marker already stored is kept). Always sets <see cref="RawOffer.Id"/>.
    /// </summary>
    Task<RawOfferSaveResult> SaveListingAsync(RawOffer offer, CancellationToken cancellationToken);

    /// <summary>Replaces row <paramref name="id"/>'s payload, content hash and fetch time in place and clears its marker.</summary>
    Task UpgradeAsync(long id, string payload, string contentHash, DateTimeOffset fetchedAt, CancellationToken cancellationToken);

    /// <summary>Clears row <paramref name="id"/>'s not-fully-read marker, keeping its payload.</summary>
    Task ClearMarkerAsync(long id, CancellationToken cancellationToken);

    /// <summary>The outcome of the criteria check stored for row <paramref name="id"/> and exactly this content hash, or null.</summary>
    Task<CriteriaCheckOutcome?> FindCheckAsync(long id, string contentHash, CancellationToken cancellationToken);

    /// <summary>Stores <paramref name="check"/> as its raw offer's criteria check, replacing an earlier one.</summary>
    Task SaveCheckAsync(OfferCriteriaCheck check, CancellationToken cancellationToken);
}
