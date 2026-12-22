namespace JobRadar.Core.Storage;

/// <summary>
/// One counted application helper submit (<c>application_helper_submits</c>): only when it was counted, in UTC. No
/// offer, text or result is kept. The page counts the rows of the last 31 days against the approved allowance.
/// </summary>
public sealed class ApplicationHelperSubmit
{
    /// <summary>Creates the submit counted at <paramref name="submittedAt"/>.</summary>
    public ApplicationHelperSubmit(DateTimeOffset submittedAt)
    {
        SubmittedAt = submittedAt.ToUniversalTime();
    }

    /// <summary>The row id.</summary>
    public long Id { get; private set; }

    /// <summary>When the submit was counted, in UTC.</summary>
    public DateTimeOffset SubmittedAt { get; private set; }
}
