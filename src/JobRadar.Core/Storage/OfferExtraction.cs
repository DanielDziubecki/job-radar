namespace JobRadar.Core.Storage;

/// <summary>The outcome of extracting one raw offer.</summary>
public enum ExtractionStatus
{
    /// <summary>A valid record was stored in <c>offers</c>.</summary>
    Succeeded,

    /// <summary>Every attempt gave invalid output; nothing was stored in <c>offers</c> for this content.</summary>
    Failed,
}

/// <summary>
/// The last extraction outcome of one raw offer, for the content hash it was extracted from. A raw offer is due
/// for extraction when it has no row here or its content hash changed since.
/// </summary>
public sealed class OfferExtraction
{
    /// <summary>
    /// The failure reason of an offer its source's criteria dropped before extraction: recorded Failed with 0 attempts,
    /// so it is skipped until its content changes. It is a criteria drop, not an extraction failure.
    /// </summary>
    public const string CriteriaFailedReason = "criteria_failed";

    /// <summary>Creates the outcome row of <paramref name="rawOfferId"/>.</summary>
    public OfferExtraction(long rawOfferId, string contentHash, ExtractionStatus status, int attempts, string? failureReason, decimal? costUsd, DateTimeOffset extractedAt)
    {
        RawOfferId = rawOfferId;
        Record(contentHash, status, attempts, failureReason, costUsd, extractedAt);
    }

    /// <summary>The raw offer; also the key.</summary>
    public long RawOfferId { get; private set; }

    /// <summary>The raw offer's content hash at the time of extraction.</summary>
    public string ContentHash { get; private set; } = string.Empty;

    /// <summary>Whether the extraction succeeded.</summary>
    public ExtractionStatus Status { get; private set; }

    /// <summary>How many model calls the extraction took; 0 only for a <see cref="CriteriaFailedReason"/> drop.</summary>
    public int Attempts { get; private set; }

    /// <summary>A fixed reason code when the extraction failed; never model output.</summary>
    public string? FailureReason { get; private set; }

    /// <summary>The sum of the costs OpenRouter reported for the calls, in USD, or null when none was reported.</summary>
    public decimal? CostUsd { get; private set; }

    /// <summary>When the extraction finished, in UTC.</summary>
    public DateTimeOffset ExtractedAt { get; private set; }

    /// <summary>Replaces the outcome with a new extraction.</summary>
    public void Record(string contentHash, ExtractionStatus status, int attempts, string? failureReason, decimal? costUsd, DateTimeOffset extractedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        var criteriaDrop = status == ExtractionStatus.Failed && failureReason == CriteriaFailedReason;
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, criteriaDrop ? 0 : 1);
        if (extractedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The extraction time must be in UTC.", nameof(extractedAt));
        }

        ContentHash = contentHash;
        Status = status;
        Attempts = attempts;
        FailureReason = failureReason;
        CostUsd = costUsd;
        ExtractedAt = extractedAt;
    }
}
