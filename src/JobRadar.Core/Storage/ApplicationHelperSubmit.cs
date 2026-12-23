namespace JobRadar.Core.Storage;

/// <summary>
/// One counted use of a paid action (<c>application_helper_submits</c>): its <see cref="Kind"/> and when it was
/// counted, in UTC. No offer, text or result is kept. Each page counts the rows of its own kind in the last 31 days
/// against its approved allowance (<see cref="UsageAllowance"/>).
/// </summary>
public sealed class ApplicationHelperSubmit
{
    /// <summary>Creates the use of <paramref name="kind"/> counted at <paramref name="submittedAt"/>.</summary>
    public ApplicationHelperSubmit(DateTimeOffset submittedAt, string kind = UsageKinds.ApplicationHelper)
    {
        if (!UsageKinds.All.Contains(kind, StringComparer.Ordinal))
        {
            throw new ArgumentException("Unknown usage kind.", nameof(kind));
        }

        SubmittedAt = submittedAt.ToUniversalTime();
        Kind = kind;
    }

    /// <summary>The row id.</summary>
    public long Id { get; private set; }

    /// <summary>When the use was counted, in UTC.</summary>
    public DateTimeOffset SubmittedAt { get; private set; }

    /// <summary>What was used: one of <see cref="UsageKinds"/>.</summary>
    public string Kind { get; private set; }
}

/// <summary>The kinds of counted use in <c>application_helper_submits.kind</c>.</summary>
public static class UsageKinds
{
    /// <summary>An application helper submit on /offers/{id}/application (the column's default).</summary>
    public const string ApplicationHelper = "application_helper";

    /// <summary>A market question on /ask.</summary>
    public const string MarketQuestion = "market_question";

    /// <summary>One model call on the source-filter step: a Check filter on /sources or /filters, or a board-fields call (#301).</summary>
    public const string SourceFilter = "source_filter";

    /// <summary>Every known kind.</summary>
    public static readonly IReadOnlyList<string> All = [ApplicationHelper, MarketQuestion, SourceFilter];
}
