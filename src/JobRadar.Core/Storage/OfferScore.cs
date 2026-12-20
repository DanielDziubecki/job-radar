namespace JobRadar.Core.Storage;

/// <summary>The outcome of scoring one offer for one profile version.</summary>
public enum ScoreStatus
{
    /// <summary>A valid score, reason and gaps were stored.</summary>
    Succeeded,

    /// <summary>Every attempt gave an invalid answer; no score is stored for this content and profile version.</summary>
    Failed,

    /// <summary>The cheap screening model rejected the offer as an obvious misfit; it never reached the strong model.</summary>
    Rejected,

    /// <summary>The vector prefilter cut the offer before scoring; it never reached a chat model.</summary>
    Cut,
}

/// <summary>
/// The last ranking outcome of one offer for one profile version (the SHA-256 of the profile file), for the raw
/// offer's content hash it was scored from. An offer is due for scoring when it has no row for the current profile
/// version or the row's content hash differs from the raw offer's current one. Failed, Rejected and Cut rows count as done.
/// </summary>
public sealed class OfferScore
{
    /// <summary>Creates the outcome row of <paramref name="offerId"/> for <paramref name="profileVersion"/>.</summary>
    public OfferScore(
        long offerId,
        string profileVersion,
        string contentHash,
        ScoreStatus status,
        int? score,
        string? reason,
        IReadOnlyList<string>? gaps,
        int attempts,
        string? failureReason,
        decimal? costUsd,
        DateTimeOffset scoredAt)
    {
        if (profileVersion is not { Length: 64 } || !profileVersion.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            throw new ArgumentException("The profile version must be a lowercase SHA-256 hex string.", nameof(profileVersion));
        }

        OfferId = offerId;
        ProfileVersion = profileVersion;
        Record(contentHash, status, score, reason, gaps, attempts, failureReason, costUsd, scoredAt);
    }

    private OfferScore()
    {
    }

    /// <summary>The offer; part of the key.</summary>
    public long OfferId { get; private set; }

    /// <summary>The lowercase SHA-256 hex of the profile file the offer was scored against; part of the key.</summary>
    public string ProfileVersion { get; private set; } = string.Empty;

    /// <summary>The raw offer's content hash at the time of scoring.</summary>
    public string ContentHash { get; private set; } = string.Empty;

    /// <summary>Whether the scoring succeeded.</summary>
    public ScoreStatus Status { get; private set; }

    /// <summary>The fit score from 0 to 100, or null when the scoring failed.</summary>
    public int? Score { get; private set; }

    /// <summary>The one-paragraph reason, or null when the scoring failed.</summary>
    public string? Reason { get; private set; }

    /// <summary>The missing skills in answer order, or null when the scoring failed.</summary>
    public IList<string>? Gaps { get; private set; }

    /// <summary>How many model calls the scoring took.</summary>
    public int Attempts { get; private set; }

    /// <summary>A fixed reason code when the scoring failed; never model output.</summary>
    public string? FailureReason { get; private set; }

    /// <summary>The sum of the costs OpenRouter reported for the calls, in USD, or null when none was reported.</summary>
    public decimal? CostUsd { get; private set; }

    /// <summary>When the scoring finished, in UTC.</summary>
    public DateTimeOffset ScoredAt { get; private set; }

    /// <summary>Replaces the outcome with a new scoring of the same offer and profile version.</summary>
    public void Record(
        string contentHash,
        ScoreStatus status,
        int? score,
        string? reason,
        IReadOnlyList<string>? gaps,
        int attempts,
        string? failureReason,
        decimal? costUsd,
        DateTimeOffset scoredAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, status == ScoreStatus.Cut ? 0 : 1);
        if (scoredAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The scoring time must be in UTC.", nameof(scoredAt));
        }

        if (status == ScoreStatus.Succeeded && (score is null || reason is null || gaps is null || failureReason is not null))
        {
            throw new ArgumentException("A succeeded score needs a score, a reason and gaps, and no failure reason.", nameof(status));
        }

        if (status == ScoreStatus.Failed && (score is not null || reason is not null || gaps is not null || failureReason is null))
        {
            throw new ArgumentException("A failed score needs a failure reason and no score, reason or gaps.", nameof(status));
        }

        if (status == ScoreStatus.Rejected && (score is not null || reason is not null || gaps is not null || failureReason is not null))
        {
            throw new ArgumentException("A rejected score needs no score, reason, gaps or failure reason.", nameof(status));
        }

        if (status == ScoreStatus.Cut && (score is not null || reason is not null || gaps is not null || failureReason is not null || costUsd is not null || attempts != 0))
        {
            throw new ArgumentException("A cut score needs no score, reason, gaps, failure reason or cost, and no attempts.", nameof(status));
        }

        ContentHash = contentHash;
        Status = status;
        Score = score;
        Reason = reason;
        Gaps = gaps?.ToList();
        Attempts = attempts;
        FailureReason = failureReason;
        CostUsd = costUsd;
        ScoredAt = scoredAt;
    }
}
