namespace JobRadar.Core.Storage;

/// <summary>
/// One committed paid tailoring attempt (<c>cv_tailoring_attempts</c>): the version's key, the attempt number (1 to 3)
/// and when it was reserved, in UTC. Written in the same transaction that increments <see cref="CvVersion.Attempts"/>;
/// the monthly allowance counts these rows by <see cref="ReservedAt"/>. No foreign key: deleting an offer and its
/// versions keeps its spent attempts in the allowance.
/// </summary>
public sealed class CvTailoringAttempt
{
    private CvTailoringAttempt()
    {
    }

    /// <summary>The offer of the version; part of the key.</summary>
    public long OfferId { get; private set; }

    /// <summary>The CV upload of the version; part of the key.</summary>
    public Guid UploadId { get; private set; }

    /// <summary>The attempt number of the version, 1 to 3; part of the key.</summary>
    public int Attempt { get; private set; }

    /// <summary>When the attempt was reserved, in UTC.</summary>
    public DateTimeOffset ReservedAt { get; private set; }
}
