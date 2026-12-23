using JobRadar.Core.Cost;
using JobRadar.Core.Profile;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Core.Storage;

/// <summary>
/// One cost approval recorded by the worker's <c>cost-project</c> command: the projected worst-case monthly LLM cost
/// of the deployed settings in one environment, at or under the budget, bound to the hash of every assumption
/// (<see cref="CostProjection"/>). Valid while the clock is before <see cref="ExpiresAt"/>.
/// </summary>
public sealed class CostApproval
{
    /// <summary>How long an approval stays valid.</summary>
    public static readonly TimeSpan Validity = TimeSpan.FromDays(30);

    /// <summary>
    /// Creates the approval of <paramref name="environment"/>, valid for <see cref="Validity"/> from <paramref name="createdAt"/>
    /// (UTC). The creation instant is first truncated to whole microseconds, PostgreSQL's timestamp precision, so the
    /// stored creation time and expiry are exactly the ones derived here and the approval holds until one tick before
    /// the recorded <see cref="ExpiresAt"/>.
    /// </summary>
    public CostApproval(string environment, string assumptionsHash, decimal projectedMonthlyUsd, bool warning, string breakdown, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(breakdown);
        if (assumptionsHash is not { Length: 64 } || !assumptionsHash.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            throw new ArgumentException("The assumptions hash must be a lowercase SHA-256 hex string.", nameof(assumptionsHash));
        }

        if (createdAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The creation time must be in UTC.", nameof(createdAt));
        }

        Environment = environment;
        AssumptionsHash = assumptionsHash;
        ProjectedMonthlyUsd = projectedMonthlyUsd;
        Warning = warning;
        Breakdown = breakdown;
        var recorded = createdAt.AddTicks(-(createdAt.UtcTicks % TimeSpan.TicksPerMicrosecond));
        CreatedAt = recorded;
        ExpiresAt = recorded + Validity;
    }

    /// <summary>The row id.</summary>
    public long Id { get; private set; }

    /// <summary>The environment the approval holds in (<c>RAILWAY_ENVIRONMENT_NAME</c>, else the host environment).</summary>
    public string Environment { get; private set; }

    /// <summary>The SHA-256 of every assumption: models, base URL, prices, limits, retries and volumes.</summary>
    public string AssumptionsHash { get; private set; }

    /// <summary>The projected worst-case monthly cost, in USD.</summary>
    public decimal ProjectedMonthlyUsd { get; private set; }

    /// <summary>Whether the projection is above 80% of the budget.</summary>
    public bool Warning { get; private set; }

    /// <summary>The per-step breakdown as JSON: an array of {step, requests, usd}.</summary>
    public string Breakdown { get; private set; }

    /// <summary>When the approval was recorded, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>The end of validity (<see cref="CreatedAt"/> + 30 days), exclusive.</summary>
    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>The approved application helper submits a month, or null when the projection had no helper step.</summary>
    public long? ApplicationHelperSubmitsPerMonth { get; init; }

    /// <summary>The approved /ask market questions a month, or null when the projection had no market block.</summary>
    public long? MarketQuestionsPerMonth { get; init; }

    /// <summary>The approved source-filter model calls a month, or null when the projection had no source-filter block.</summary>
    public long? SourceFilterCallsPerMonth { get; init; }
}

/// <summary>The approved monthly tailoring allowance, not a balance, and the approval that authorized it.</summary>
public sealed record ApprovedTailoringAllowance(long MonthlyAttempts, CostApproval Approval);

/// <summary>Finding the cost approval that holds for the current settings.</summary>
public static class CostApprovals
{
    /// <summary>The variable Railway sets to the environment's name.</summary>
    public const string RailwayEnvironmentSetting = "RAILWAY_ENVIRONMENT_NAME";

    /// <summary>The environment an approval is bound to: <c>RAILWAY_ENVIRONMENT_NAME</c> when set, else <paramref name="hostEnvironmentName"/>.</summary>
    public static string EnvironmentOf(IConfiguration configuration, string hostEnvironmentName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var railway = configuration[RailwayEnvironmentSetting];
        return string.IsNullOrWhiteSpace(railway) ? hostEnvironmentName : railway.Trim();
    }

    /// <summary>
    /// The newest approval for <paramref name="environment"/> whose hash equals the hash of the settings in
    /// <paramref name="configuration"/> and which is still valid at <paramref name="now"/> (now &lt; ExpiresAt), or null.
    /// Settings that cannot be approved have no valid approval.
    /// </summary>
    public static async Task<CostApproval?> FindValidAsync(
        OfferDbContext context, IConfiguration configuration, string environment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var projection = CostProjection.Evaluate(configuration);
        if (!projection.Approved || projection.AssumptionsHash is not { } hash)
        {
            return null;
        }

        return await FindValidByHashAsync(context, hash, environment, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the monthly tailoring allowance only when the live settings and the settings bound by the worker have
    /// the same approvable projection and it has an unexpired approval in this environment.
    /// </summary>
    public static async Task<ApprovedTailoringAllowance?> FindTailoringAllowanceAsync(
        OfferDbContext context, IConfiguration configuration, EffectiveLlmSettings effective,
        string environment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(effective);
        using var frozen = (ConfigurationRoot)new ConfigurationBuilder().AddInMemoryCollection(configuration.AsEnumerable()).Build();
        if (effective.MatchingProjection(frozen) is not { TailoringAttemptsPerMonth: { } attempts, AssumptionsHash: { } hash })
        {
            return null;
        }

        var approval = await FindValidByHashAsync(context, hash, environment, now, cancellationToken).ConfigureAwait(false);
        return approval is null ? null : new ApprovedTailoringAllowance(attempts, approval);
    }

    /// <summary>
    /// The application helper allowance of the newest approval for <paramref name="environment"/> (by creation time,
    /// then id) that is still valid at <paramref name="now"/> and has a helper allowance, or null. The hash is not
    /// matched: the api does not hold the worker's cost settings.
    /// </summary>
    public static Task<long?> FindApplicationHelperAllowanceAsync(
        OfferDbContext context, string environment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var utcNow = now.ToUniversalTime();
        return context.CostApprovals.AsNoTracking()
            .Where(a => a.Environment == environment && a.ExpiresAt > utcNow && a.ApplicationHelperSubmitsPerMonth != null)
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .Select(a => a.ApplicationHelperSubmitsPerMonth)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The /ask market question allowance of the newest approval for <paramref name="environment"/> (by creation time,
    /// then id) that is still valid at <paramref name="now"/> and has a market allowance, or null. Like
    /// <see cref="FindApplicationHelperAllowanceAsync"/>, the hash is not matched.
    /// </summary>
    public static Task<long?> FindMarketQuestionAllowanceAsync(
        OfferDbContext context, string environment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var utcNow = now.ToUniversalTime();
        return context.CostApprovals.AsNoTracking()
            .Where(a => a.Environment == environment && a.ExpiresAt > utcNow && a.MarketQuestionsPerMonth != null)
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .Select(a => a.MarketQuestionsPerMonth)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The source-filter call allowance of the newest approval for <paramref name="environment"/> (by creation time,
    /// then id) that is still valid at <paramref name="now"/> and has a source-filter allowance, or null. Like
    /// <see cref="FindApplicationHelperAllowanceAsync"/>, the hash is not matched.
    /// </summary>
    public static Task<long?> FindSourceFilterAllowanceAsync(
        OfferDbContext context, string environment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var utcNow = now.ToUniversalTime();
        return context.CostApprovals.AsNoTracking()
            .Where(a => a.Environment == environment && a.ExpiresAt > utcNow && a.SourceFilterCallsPerMonth != null)
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .Select(a => a.SourceFilterCallsPerMonth)
            .FirstOrDefaultAsync(cancellationToken);
    }

    internal static Task<CostApproval?> FindValidByHashAsync(
        OfferDbContext context, string hash, string environment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var utcNow = now.ToUniversalTime();
        return context.CostApprovals.AsNoTracking()
            .Where(a => a.Environment == environment && a.AssumptionsHash == hash && a.ExpiresAt > utcNow)
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
