namespace JobRadar.Core.Storage;

/// <summary>An offer exactly as fetched from a source; one row per (source, external id).</summary>
public sealed class RawOffer
{
    /// <summary>Creates a raw offer. <paramref name="fetchedAt"/> must be in UTC.</summary>
    public RawOffer(string source, string externalId, DateTimeOffset fetchedAt, string payload, string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalId);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        if (fetchedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The fetch time must be in UTC.", nameof(fetchedAt));
        }

        Source = source;
        ExternalId = externalId;
        FetchedAt = fetchedAt;
        Payload = payload;
        ContentHash = contentHash;
    }

    /// <summary>The database key.</summary>
    public long Id { get; internal set; }

    /// <summary>The source the offer came from, e.g. a job board name.</summary>
    public string Source { get; private set; }

    /// <summary>The offer's id at its source.</summary>
    public string ExternalId { get; private set; }

    /// <summary>When the offer was fetched, in UTC.</summary>
    public DateTimeOffset FetchedAt { get; private set; }

    /// <summary>The payload as fetched, stored verbatim.</summary>
    public string Payload { get; private set; }

    /// <summary>The lowercase SHA-256 hex of the payload, supplied by the caller.</summary>
    public string ContentHash { get; private set; }

    /// <summary>
    /// When the offer was first stored with its listing content only because its own page wasn't read (UTC), or null
    /// when it is fully read or its source has no detail part (#271).
    /// </summary>
    public DateTimeOffset? NotFullyReadSince { get; internal set; }
}
