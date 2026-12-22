namespace JobRadar.Core.Storage;

/// <summary>Where a tailored CV version is in its life.</summary>
public enum CvVersionStatus
{
    /// <summary>
    /// Queued by a 👍, or an attempt is running; <see cref="CvVersion.SourceText"/> holds the CV snapshot. A Generating row
    /// with <see cref="CvVersion.Attempts"/> above zero and no worker holding its lock is an interrupted attempt.
    /// </summary>
    Generating,

    /// <summary>Done: <see cref="CvVersion.ResultText"/> and <see cref="CvVersion.Evidence"/> are set, the snapshot is gone.</summary>
    Ready,

    /// <summary>
    /// An attempt failed: <see cref="CvVersion.FailureReason"/> is set. While <see cref="CvVersion.NextAttemptAt"/> is set
    /// the snapshot is kept and the worker tries again from then; otherwise it failed finally and the snapshot is gone.
    /// </summary>
    Failed,
}

/// <summary>
/// One tailored CV version (<c>cv_versions</c>): at most one per offer and accepted CV upload (the key). Queued in
/// <see cref="CvVersionStatus.Generating"/> by the owner's 👍 with the exact extracted text of the CV at that moment in
/// <see cref="SourceText"/>, so replacing the CV later never changes its source. The Ready payload contract:
/// <see cref="ResultText"/> (text) and <see cref="Evidence"/> (a jsonb array of exact source-text excerpts, in output
/// order) are null unless Ready; <see cref="SourceText"/> is null once Ready or finally Failed;
/// <see cref="FailureReason"/> is a fixed code, null unless Failed. Private data: never logged.
/// </summary>
public sealed class CvVersion
{
    private CvVersion()
    {
    }

    /// <summary>The offer; part of the key.</summary>
    public long OfferId { get; private set; }

    /// <summary>The <see cref="OwnerCv.UploadId"/> of the CV upload it was queued from; part of the key.</summary>
    public Guid UploadId { get; private set; }

    /// <summary>The version's status.</summary>
    public CvVersionStatus Status { get; private set; }

    /// <summary>The CV's exact extracted text when it was queued; kept while a retry is scheduled, null once Ready or finally Failed.</summary>
    public string? SourceText { get; private set; }

    /// <summary>The tailored CV text; null unless Ready.</summary>
    public string? ResultText { get; private set; }

    /// <summary>A JSON array of the exact source-text excerpts the result uses, in output order; null unless Ready.</summary>
    public string? Evidence { get; private set; }

    /// <summary>How many paid generation attempts were committed (counted before each call, never undone; at most 3); each also has its <c>cv_tailoring_attempts</c> row.</summary>
    public int Attempts { get; private set; }

    /// <summary>A fixed reason code when Failed (finally or until the retry); never model output.</summary>
    public string? FailureReason { get; private set; }

    /// <summary>The earliest retry time of a Failed version that keeps its snapshot, in UTC; null otherwise.</summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    /// <summary>When the 👍 queued it, in UTC.</summary>
    public DateTimeOffset QueuedAt { get; private set; }
}
