using System.Data.Common;
using System.Text.Json;
using JobRadar.Core.Cv;
using JobRadar.Core.Database;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Redaction;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Cv;

/// <summary>
/// The tailoring queue consumer (#181): polls <c>cv_versions</c> independently of the daily digest and tailors each queued
/// or retry-due version with <see cref="CvTailor"/> from its own captured CV snapshot. Before every attempt it checks
/// the private-data guard and the tailoring cost approval, then, under the version's own session advisory lock,
/// commits the attempt (the paid reservation) by incrementing <see cref="CvVersion.Attempts"/> and recording a
/// <see cref="CvTailoringAttempt"/> row, counted by its reservation time against the approved monthly allowance, before the CV text is read or a request is sent. A transient failure is stored as
/// <see cref="CvVersionStatus.Failed"/> with the snapshot and a retry time (1 minute after the first, 5 after the
/// second); at most <see cref="MaxAttempts"/> attempts. A counted attempt whose worker stopped is recorded as
/// <see cref="InterruptedReason"/> and never replayed. Logs carry only status codes, counts and exception types.
/// </summary>
public sealed partial class CvTailoringHostedService(
    IServiceScopeFactory scopes,
    IServiceProvider services,
    IDbConnectionFactory connections,
    PrivateDataGuard guard,
    IConfiguration configuration,
    EffectiveLlmSettings effective,
    IHostEnvironment environment,
    TimeProvider timeProvider,
    ILogger<CvTailoringHostedService> logger) : BackgroundService
{
    /// <summary>The most attempts one version gets.</summary>
    public const int MaxAttempts = 3;

    /// <summary>The fixed code of an attempt whose worker stopped before recording its outcome.</summary>
    public const string InterruptedReason = "attempt_interrupted";

    /// <summary>The fixed code of a transient provider failure (no status, 408, 429 or 5xx).</summary>
    public const string TransientReason = "provider_unavailable";

    /// <summary>The fixed code of a provider failure that is not retried.</summary>
    public const string RejectedReason = "provider_rejected";

    /// <summary>The fixed code of an unexpected failure of the attempt.</summary>
    public const string ErrorReason = "attempt_failed";

    /// <summary>How often the queue is polled.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    /// <summary>The window the approved monthly allowance is counted over (the projection's 31-day month).</summary>
    public static readonly TimeSpan AllowanceWindow = TimeSpan.FromDays(31);

    // Serializes reservations across workers so two versions cannot both take the last attempt of the allowance.
    private const long ReservationLockKey = 5363613787182358899;

    /// <summary>The minimum wait before the attempt after <paramref name="attempts"/> committed attempts.</summary>
    public static TimeSpan RetryDelay(int attempts) => attempts <= 1 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ProcessDueAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    LogPollFailed(logger, exception.GetType().Name);
                }

                await Task.Delay(PollInterval, timeProvider, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown: an attempt in flight stays counted and is recorded as interrupted by the next worker.
        }
    }

    /// <summary>One poll: every queued or retry-due version, one at a time, while the gates stay open.</summary>
    internal async Task ProcessDueAsync(CancellationToken cancellationToken)
    {
        // A closed guard touches nothing, not even the database.
        if (!guard.Evaluate().IsOpen)
        {
            return;
        }

        List<VersionKey> due;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            if (await AllowanceAsync(context, cancellationToken).ConfigureAwait(false) is null)
            {
                return;
            }

            var now = timeProvider.GetUtcNow().ToUniversalTime();
            // Metadata only: never the snapshot.
            due = await context.CvVersions.AsNoTracking()
                .Where(v => v.Status == CvVersionStatus.Generating
                    || (v.Status == CvVersionStatus.Failed && v.NextAttemptAt != null && v.NextAttemptAt <= now))
                .OrderBy(v => v.QueuedAt)
                .Select(v => new VersionKey(v.OfferId, v.UploadId))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var key in due)
        {
            if (!await ProcessAsync(key, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>The allowance when the guard is open for the database and the tailoring approval holds now; else null.</summary>
    private async Task<long?> AllowanceAsync(OfferDbContext context, CancellationToken cancellationToken)
    {
        if (!guard.Evaluate().IsOpen)
        {
            return null;
        }

        try
        {
            guard.EnsureOpenFor(context);
        }
        catch (PrivateDataLockedException)
        {
            return null;
        }

        var allowance = await CostApprovals.FindTailoringAllowanceAsync(
            context, configuration, effective, CostApprovals.EnvironmentOf(configuration, environment.EnvironmentName),
            timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return allowance?.MonthlyAttempts;
    }

    /// <summary>Owns one version through claim, dispatch and outcome; false when the gates closed and the poll stops.</summary>
    private async Task<bool> ProcessAsync(VersionKey key, CancellationToken cancellationToken)
    {
        var lockConnection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (lockConnection.ConfigureAwait(false))
        {
            if (!await TryLockAsync(lockConnection, key, cancellationToken).ConfigureAwait(false))
            {
                return true; // A live attempt elsewhere owns it.
            }

            try
            {
                return await ProcessOwnedAsync(key, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await UnlockAsync(lockConnection, key).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> ProcessOwnedAsync(VersionKey key, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            var now = timeProvider.GetUtcNow().ToUniversalTime();
            var state = await context.CvVersions.AsNoTracking()
                .Where(v => v.OfferId == key.OfferId && v.UploadId == key.UploadId)
                .Select(v => new { v.Status, v.Attempts, v.NextAttemptAt })
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                return true;
            }

            if (state.Status == CvVersionStatus.Generating && state.Attempts > 0)
            {
                // Counted but no outcome and nobody holds the lock: the attempt was interrupted. Never replayed.
                await RecordFailureAsync(context, key, state.Attempts, InterruptedReason, retryable: true, cancellationToken).ConfigureAwait(false);
                return true;
            }

            var due = state.Status == CvVersionStatus.Generating
                || (state.Status == CvVersionStatus.Failed && state.NextAttemptAt is { } next && next <= now);
            if (!due)
            {
                return true;
            }

            // Every attempt checks the gates again, before anything private is read or reserved.
            if (await AllowanceAsync(context, cancellationToken).ConfigureAwait(false) is not { } allowance)
            {
                return false;
            }

            var attempt = await ReserveAsync(context, key, state.Status, state.Attempts, allowance, now, cancellationToken).ConfigureAwait(false);
            if (attempt is null)
            {
                return false; // Out of allowance (or the row moved on): nothing is sent.
            }

            await DispatchAsync(context, key, attempt.Value, cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    /// <summary>
    /// Commits the attempt: under the reservation lock, the <c>cv_tailoring_attempts</c> rows reserved within the allowance
    /// window must be below the allowance; then the version's <see cref="CvVersion.Attempts"/> is incremented and the
    /// attempt's row is inserted with <paramref name="now"/>, all in one transaction. Returns the attempt number, or null
    /// (nothing committed).
    /// </summary>
    private static async Task<int?> ReserveAsync(
        OfferDbContext context, VersionKey key, CvVersionStatus status, int attempts, long allowance, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - AllowanceWindow;
        var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            await context.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({ReservationLockKey})", cancellationToken).ConfigureAwait(false);
            var used = await context.CvTailoringAttempts.LongCountAsync(a => a.ReservedAt >= since, cancellationToken).ConfigureAwait(false);
            if (used >= allowance)
            {
                return null;
            }

            var statusName = status.ToString();
            var updated = await context.Database.ExecuteSqlAsync(
                $"""
                UPDATE cv_versions
                   SET attempts = attempts + 1, status = {nameof(CvVersionStatus.Generating)}, failure_reason = NULL, next_attempt_at = NULL
                 WHERE offer_id = {key.OfferId} AND upload_id = {key.UploadId} AND attempts = {attempts} AND status = {statusName}
                """,
                cancellationToken).ConfigureAwait(false);
            if (updated != 1)
            {
                return null;
            }

            var attempt = attempts + 1;
            await context.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO cv_tailoring_attempts (offer_id, upload_id, attempt, reserved_at)
                VALUES ({key.OfferId}, {key.UploadId}, {attempt}, {now})
                """,
                cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return attempt;
        }
    }

    private async Task DispatchAsync(OfferDbContext context, VersionKey key, int attempt, CancellationToken cancellationToken)
    {
        // The reservation is committed; a gate that closed since stops the send and the reservation is not reused.
        try
        {
            guard.EnsureOpenFor(context);
        }
        catch (PrivateDataLockedException)
        {
            await RecordFailureAsync(context, key, attempt, InterruptedReason, retryable: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        var source = await context.CvVersions.AsNoTracking()
            .Where(v => v.OfferId == key.OfferId && v.UploadId == key.UploadId)
            .Select(v => v.SourceText)
            .SingleAsync(cancellationToken).ConfigureAwait(false);
        var offer = await context.Offers.AsNoTracking().SingleAsync(o => o.Id == key.OfferId, cancellationToken).ConfigureAwait(false);
        var redaction = services.GetService<ProfileRedactionState>();
        redaction?.Add(source);
        if (string.IsNullOrWhiteSpace(source))
        {
            await RecordFailureAsync(context, key, attempt, "source_missing", retryable: false, cancellationToken).ConfigureAwait(false);
            return;
        }

        string? failure;
        bool retryable;
        TailoringResult? result = null;
        try
        {
            var prompt = await services.GetRequiredService<IPromptProvider>().GetAsync(EmbeddedPrompts.Tailoring, cancellationToken).ConfigureAwait(false);
            var client = services.GetRequiredKeyedService<IChatClient>(LlmSteps.Tailoring);
            result = await new CvTailor(guard, redaction).TailorAsync(client, prompt, source, offer, cancellationToken).ConfigureAwait(false);
            (failure, retryable) = result.Succeeded ? (null, false) : (result.FailureReason ?? "no_valid_blocks", false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // Shutdown: the attempt stays counted and is recorded as interrupted by the next worker.
        }
        catch (LlmInputTooLargeException)
        {
            (failure, retryable) = (LlmInputTooLargeException.ReasonCode, false);
        }
        catch (LlmRequestFailedException exception)
        {
            var transient = exception.Status is null or 408 or 429 or >= 500;
            (failure, retryable) = transient ? (TransientReason, true) : (RejectedReason, false);
            LogAttemptFailed(logger, attempt, exception.GetType().Name, exception.Status);
        }
        catch (Exception exception)
        {
            (failure, retryable) = (ErrorReason, true);
            LogAttemptFailed(logger, attempt, exception.GetType().Name, null);
        }

        if (failure is null && result is not null)
        {
            var text = string.Join('\n', result.Statements.Select(s => s.Text));
            var evidence = JsonSerializer.Serialize(result.Statements.Select(s => s.Evidence).ToArray());
            redaction?.Add(text);
            var updated = await context.Database.ExecuteSqlAsync(
                $"""
                UPDATE cv_versions
                   SET status = {nameof(CvVersionStatus.Ready)}, result_text = {text}, evidence = CAST({evidence} AS jsonb),
                       source_text = NULL, failure_reason = NULL, next_attempt_at = NULL
                 WHERE offer_id = {key.OfferId} AND upload_id = {key.UploadId} AND attempts = {attempt} AND status = {nameof(CvVersionStatus.Generating)}
                """,
                CancellationToken.None).ConfigureAwait(false);
            LogOutcome(logger, attempt, updated == 1 ? "ready" : "stale", result.Statements.Count);
            return;
        }

        await RecordFailureAsync(context, key, attempt, failure ?? ErrorReason, retryable, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Records Failed for the attempt <paramref name="attempts"/>: below the cap a retryable failure keeps the snapshot and
    /// schedules the next attempt after <see cref="RetryDelay"/>; otherwise the snapshot is cleared and nothing is scheduled.
    /// </summary>
    private async Task RecordFailureAsync(
        OfferDbContext context, VersionKey key, int attempts, string reason, bool retryable, CancellationToken cancellationToken)
    {
        DateTimeOffset? next = retryable && attempts < MaxAttempts ? timeProvider.GetUtcNow().ToUniversalTime() + RetryDelay(attempts) : null;
        var keep = next is not null;
        await context.Database.ExecuteSqlAsync(
            $"""
            UPDATE cv_versions
               SET status = {nameof(CvVersionStatus.Failed)}, failure_reason = {reason}, next_attempt_at = {next},
                   source_text = CASE WHEN {keep} THEN source_text ELSE NULL END, result_text = NULL, evidence = NULL
             WHERE offer_id = {key.OfferId} AND upload_id = {key.UploadId} AND attempts = {attempts} AND status = {nameof(CvVersionStatus.Generating)}
            """,
            cancellationToken).ConfigureAwait(false);
        LogOutcome(logger, attempts, keep ? "retry_scheduled:" + reason : "failed:" + reason, 0);
    }

    private static async Task<bool> TryLockAsync(DbConnection connection, VersionKey key, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = "SELECT pg_try_advisory_lock(hashtextextended(@k, 0))";
            AddKey(command, key);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }
    }

    private static async Task UnlockAsync(DbConnection connection, VersionKey key)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = "SELECT pg_advisory_unlock(hashtextextended(@k, 0))";
            AddKey(command, key);
            await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static void AddKey(DbCommand command, VersionKey key)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = "k";
        parameter.Value = LockName(key);
        command.Parameters.Add(parameter);
    }

    /// <summary>The per-version lock name, hashed to the session advisory lock key (its own namespace).</summary>
    internal static string LockName(VersionKey key) => $"jobradar.cv_version:{key.OfferId}:{key.UploadId:N}";

    [LoggerMessage(Level = LogLevel.Information, Message = "CV tailoring attempt {Attempt} outcome {Outcome} ({KeptCount} lines kept)")]
    private static partial void LogOutcome(ILogger logger, int attempt, string outcome, int keptCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CV tailoring attempt {Attempt} failed ({ExceptionType}, status {Status})")]
    private static partial void LogAttemptFailed(ILogger logger, int attempt, string exceptionType, int? status);

    [LoggerMessage(Level = LogLevel.Error, Message = "CV tailoring poll failed ({ExceptionType})")]
    private static partial void LogPollFailed(ILogger logger, string exceptionType);

    /// <summary>The key of one version.</summary>
    internal readonly record struct VersionKey(long OfferId, Guid UploadId);
}
