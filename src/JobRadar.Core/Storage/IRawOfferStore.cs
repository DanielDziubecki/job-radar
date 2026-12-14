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

/// <summary>Stores raw offers idempotently, one row per (source, external id).</summary>
public interface IRawOfferStore
{
    /// <summary>Inserts the offer, updates the existing row when its content hash differs, or leaves it unchanged.</summary>
    Task<RawOfferSaveResult> SaveAsync(RawOffer offer, CancellationToken cancellationToken);
}
