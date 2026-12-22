namespace JobRadar.Core.Storage;

/// <summary>The outcome of checking one raw offer against its source's criteria.</summary>
public enum CriteriaCheckOutcome
{
    /// <summary>The offer was judged and kept.</summary>
    Checked,

    /// <summary>The offer was judged and dropped: it is not extracted.</summary>
    Dropped,

    /// <summary>The judge could not be asked or answered unusably; the offer goes on unchecked.</summary>
    NotChecked,
}

/// <summary>
/// The last criteria check of one raw offer (<c>offer_criteria_checks</c>), for the content hash it was judged on:
/// the outcome, the per-criterion verdicts as opaque JSON, a fixed reason code, the cost and when it ran.
/// </summary>
public sealed class OfferCriteriaCheck
{
    /// <summary>Creates the check row of <paramref name="rawOfferId"/>.</summary>
    public OfferCriteriaCheck(long rawOfferId, string contentHash, CriteriaCheckOutcome outcome, string? verdicts, string? reasonCode, decimal? costUsd, DateTimeOffset checkedAt)
    {
        RawOfferId = rawOfferId;
        Record(contentHash, outcome, verdicts, reasonCode, costUsd, checkedAt);
    }

    /// <summary>The raw offer; also the key.</summary>
    public long RawOfferId { get; private set; }

    /// <summary>The raw offer's content hash at the time of the check.</summary>
    public string ContentHash { get; private set; } = string.Empty;

    /// <summary>What the check decided.</summary>
    public CriteriaCheckOutcome Outcome { get; private set; }

    /// <summary>The verdict per criterion (id, meets/fails/unclear, probability) as JSON text, or null when none.</summary>
    public string? Verdicts { get; private set; }

    /// <summary>A fixed reason code; never model output.</summary>
    public string? ReasonCode { get; private set; }

    /// <summary>The cost OpenRouter reported, in USD, or null when none was reported.</summary>
    public decimal? CostUsd { get; private set; }

    /// <summary>When the check finished, in UTC.</summary>
    public DateTimeOffset CheckedAt { get; private set; }

    /// <summary>Replaces the outcome with a new check.</summary>
    public void Record(string contentHash, CriteriaCheckOutcome outcome, string? verdicts, string? reasonCode, decimal? costUsd, DateTimeOffset checkedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        OfferSource.ValidateJson(verdicts, nameof(verdicts));
        if (checkedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The check time must be in UTC.", nameof(checkedAt));
        }

        ContentHash = contentHash;
        Outcome = outcome;
        Verdicts = verdicts;
        ReasonCode = reasonCode;
        CostUsd = costUsd;
        CheckedAt = checkedAt;
    }
}
