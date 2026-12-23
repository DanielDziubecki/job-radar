namespace JobRadar.Core.Ingestion;

/// <summary>A place offers come from, such as the fixture directory or a job board.</summary>
public interface IOfferSource
{
    /// <summary>The settings this source was created with: its name, the user agent, its rate limit and cadence.</summary>
    OfferSourceSettings Settings { get; }

    /// <summary>
    /// Why the source reads nothing in this run on purpose (a fixed reason code, never content), or null when it is to
    /// be fetched. Asked once per run, before <see cref="FetchAsync"/>; a skipped source is not a failed one.
    /// </summary>
    string? SkipReason() => null;

    /// <summary>
    /// Yields every offer the source currently has, plus one failed item per entry it could not read.
    /// Throws when the source as a whole cannot be read.
    /// </summary>
    IAsyncEnumerable<SourceItem> FetchAsync(CancellationToken cancellationToken);
}

/// <summary>
/// A source that can open one listing offer's own page (a Board source's plan <see cref="DetailPart"/>, #271), through
/// the same fetcher and pacing as its listing.
/// </summary>
public interface IOfferPageSource
{
    /// <summary>Whether the source's plan has a detail part; without one no page is opened.</summary>
    bool HasDetailPart { get; }

    /// <summary>Reads <paramref name="offer"/>'s full content from its page; a failure is a reason code, never a throw.</summary>
    Task<OfferPageResult> ReadPageAsync(SourceOffer offer, CancellationToken cancellationToken);
}

/// <summary>Creates the sources of one kind (e.g. <c>Fixture</c>) from their settings.</summary>
public interface IOfferSourceFactory
{
    /// <summary>The kind this factory creates, matched against <see cref="OfferSourceOptions.Kind"/>.</summary>
    string Kind { get; }

    /// <summary>Creates a source with the given settings.</summary>
    IOfferSource Create(OfferSourceSettings settings);
}

/// <summary>
/// What a source is given: its configured name and kind, the global user agent, and its own rate limit
/// (requests per minute), cadence and directory, plus optional reader-specific addresses and filters (passed
/// through verbatim; null when not set). <c>Criteria</c> is a managed source's confirmed <see cref="SourceCriteria"/> JSON,
/// or null for a source without criteria and for every configured source. <c>ReadPlan</c> is a managed Board source's saved
/// <see cref="Ingestion.ReadPlan"/> JSON, or null for every other source. Sources apply these themselves (an HTTP source gets per-source pacing from its
/// <see cref="PublicSourceFetcher"/>); the worker does not enforce them.
/// </summary>
public sealed record OfferSourceSettings(
    string Name,
    string Kind,
    string UserAgent,
    int RateLimit,
    TimeSpan Cadence,
    string? Directory,
    string? Address = null,
    string? Filter = null,
    string? Url = null,
    string? Technology = null,
    string? City = null,
    string? Technologies = null,
    string? Cities = null,
    string? Criteria = null,
    string? ReadPlan = null);

/// <summary>One offer as read from a source: its id at the source and its raw content, verbatim.</summary>
public sealed record SourceOffer(string ExternalId, string Payload);

/// <summary>One entry yielded by a source: either an offer or the name of an entry that could not be read.</summary>
public sealed class SourceItem
{
    private SourceItem(SourceOffer? offer, string? failedEntry, string? failureReason)
    {
        Offer = offer;
        FailedEntry = failedEntry;
        FailureReason = failureReason;
    }

    /// <summary>The offer, or null when this entry failed.</summary>
    public SourceOffer? Offer { get; }

    /// <summary>The name of the entry that failed (e.g. a file name, never its content), or null for an offer.</summary>
    public string? FailedEntry { get; }

    /// <summary>Why the entry failed, as fixed text that never quotes the entry's content; null for an offer.</summary>
    public string? FailureReason { get; }

    /// <summary>An offer read successfully.</summary>
    public static SourceItem Fetched(SourceOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        return new SourceItem(offer, null, null);
    }

    /// <summary>An entry that was skipped because it was malformed or a duplicate.</summary>
    public static SourceItem Failed(string entry, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new SourceItem(null, entry, reason);
    }
}
