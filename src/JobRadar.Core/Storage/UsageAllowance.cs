using JobRadar.Core.Cost;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Storage;

/// <summary>
/// The run-time brake on a paid action with a monthly allowance (#254, shared by /ask since #300): under a transaction
/// advisory lock, the allowance of the newest unexpired approval of the environment, against the uses of the same
/// kind in the last 31 days. Either refuses with a reason code, or commits one use row before the caller makes its
/// first model call, so a call that later fails still counts.
/// </summary>
public static class UsageAllowance
{
    /// <summary>The refusal reason when no unexpired approval of this environment has the allowance.</summary>
    public const string NoApprovalReason = "no_approval";

    /// <summary>The refusal reason when the uses of the last 31 days reached the allowance.</summary>
    public const string AllowanceUsedUpReason = "allowance_used_up";

    /// <summary>The window the uses are counted in.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(CostProjection.DaysPerMonth);

    /// <summary>The advisory lock that serializes the count and the insert of a use.</summary>
    private const long LockKey = 7302551840718442031;

    /// <summary>
    /// Takes one use of <paramref name="kind"/> at <paramref name="now"/>: returns <see cref="NoApprovalReason"/> when
    /// <paramref name="findAllowance"/> finds none, <see cref="AllowanceUsedUpReason"/> when the uses of that kind
    /// since <paramref name="now"/> − <see cref="Window"/> reached it, or null after committing one row.
    /// </summary>
    public static async Task<string?> TryTakeAsync(
        OfferDbContext context,
        string kind,
        string environment,
        DateTimeOffset now,
        Func<OfferDbContext, string, DateTimeOffset, CancellationToken, Task<long?>> findAllowance,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(findAllowance);
        if (!UsageKinds.All.Contains(kind, StringComparer.Ordinal))
        {
            throw new ArgumentException("Unknown usage kind.", nameof(kind));
        }

        var utcNow = now.ToUniversalTime();
        var since = utcNow - Window;
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await context.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockKey})", cancellationToken).ConfigureAwait(false);
        if (await findAllowance(context, environment, utcNow, cancellationToken).ConfigureAwait(false) is not { } allowance)
        {
            return NoApprovalReason;
        }

        var used = await context.ApplicationHelperSubmits
            .LongCountAsync(s => s.Kind == kind && s.SubmittedAt > since, cancellationToken).ConfigureAwait(false);
        if (used >= allowance)
        {
            return AllowanceUsedUpReason;
        }

        await context.Database.ExecuteSqlAsync(
            $"INSERT INTO application_helper_submits (submitted_at, kind) VALUES ({utcNow}, {kind})", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return null;
    }
}
