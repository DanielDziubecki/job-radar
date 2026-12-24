using JobRadar.Core.Database;
using JobRadar.Core.Pipeline;
using JobRadar.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Pipeline;

/// <summary>
/// Runs the sources the owner asked to run now (<c>offer_sources.run_requested_at</c>, set by 'Run now' on /sources).
/// Every <see cref="PollInterval"/> it lists the pending requests, oldest first, and handles each under the run lock
/// (<see cref="IPipelineRunGate"/>, shared with the daily schedule and <c>run-pipeline</c>), waiting as long as another
/// run holds it. While the scheduler is paused the request ends as a Failed fetch with <see cref="SchedulerPausedReason"/>;
/// a request on a retired kind (<see cref="OfferSource.IsRetiredKind"/>) is only cleared, before the paused check, and a
/// disabled source is only cleared; otherwise <see cref="IDailyPipeline"/> runs as a preview limited to that source
/// (<see cref="PipelineRunOptions.ManagedSourceKey"/>), so no digest is recorded and Ingestion records the fetch result.
/// The request is then cleared for the archive key that was handled, so a request for a source replaced meanwhile stays
/// for the next poll. Once the lock is taken the pipeline runs for at most <see cref="PipelineOptions.RunNowTimeout"/>
/// (<c>Pipeline:RunNow:Timeout</c>; the wait for the lock is not limited): when that passes it is cancelled and the
/// source ends Failed with <see cref="RunNowTimeoutReason"/>; when it throws, Failed with <see cref="RunNowFailedReason"/>.
/// Worker shutdown keeps the request for the next start. A run-now never records a scheduled run start. A worker with no database connection string has no
/// requests to read and does not poll. Logs carry ids, reason codes and exception types only.
/// </summary>
public sealed partial class RunNowService(
    IDailyPipeline pipeline,
    IPipelineRunGate gate,
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    IOptions<PipelineOptions> options,
    TimeProvider timeProvider,
    ILogger<RunNowService> logger) : BackgroundService
{
    /// <summary>How often pending run requests are looked for.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    /// <summary>The failure reason recorded on a source whose run-now was refused because the scheduler is paused.</summary>
    public const string SchedulerPausedReason = "scheduler_paused";

    /// <summary>The failure reason recorded on a source whose run-now pipeline outlasted the run-now timeout.</summary>
    public const string RunNowTimeoutReason = "run_now_timeout";

    /// <summary>The failure reason recorded on a source whose run-now pipeline threw.</summary>
    public const string RunNowFailedReason = "run_now_failed";

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString(NpgsqlConnectionFactory.ConnectionStringName)))
        {
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(PollInterval, timeProvider, stoppingToken).ConfigureAwait(false);
                await PollAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown requested: a request not handled yet stays for the next start.
        }
    }

    private async Task PollAsync(CancellationToken stoppingToken)
    {
        IReadOnlyList<OfferSource> requests;
        try
        {
            requests = await WithStoreAsync(store => store.ListRunRequestsAsync(stoppingToken)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            LogPollFailed(logger, exception.GetType().Name);
            return;
        }

        foreach (var request in requests)
        {
            stoppingToken.ThrowIfCancellationRequested();
            try
            {
                await RunOnceAsync(request, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // A store or lock failure (a pipeline failure is recorded and logged in RunOnceAsync): one failed request
                // must not stop the others or the worker.
                LogRunFailed(logger, request.Id, exception.GetType().Name);
            }
        }
    }

    private async Task RunOnceAsync(OfferSource request, CancellationToken stoppingToken)
    {
        var lease = await gate.AcquireAsync(stoppingToken).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var archiveKey = request.ArchiveKey;
            if (OfferSource.IsRetiredKind(request.Kind))
            {
                // A retired kind (#365) is never read: the request is only cleared and the last result stays, even while paused.
                await ClearAsync(request, stoppingToken).ConfigureAwait(false);
                LogSkippedRetired(logger, request.Id);
                return;
            }

            if (await gate.IsPausedAsync(stoppingToken).ConfigureAwait(false))
            {
                // Recorded before the request is cleared, so the row never shows its old result after 'Running…'.
                var result = new OfferSourceFetchResult(timeProvider.GetUtcNow().ToUniversalTime(), OfferSourceFetchStatus.Failed, 0, SchedulerPausedReason);
                await WithStoreAsync(store => store.RecordFetchResultAsync(archiveKey, result, stoppingToken)).ConfigureAwait(false);
                await ClearAsync(request, stoppingToken).ConfigureAwait(false);
                LogRefusedWhilePaused(logger, request.Id, SchedulerPausedReason);
                return;
            }

            var current = await WithStoreAsync(store => store.FindAsync(request.Id, stoppingToken)).ConfigureAwait(false);
            if (current is null || !current.Enabled)
            {
                // Turned off (or removed) since the request: nothing is fetched and the last result stays.
                await ClearAsync(request, stoppingToken).ConfigureAwait(false);
                LogSkippedDisabled(logger, request.Id);
                return;
            }

            LogRunStarted(logger, request.Id);
            var started = timeProvider.GetTimestamp();
            using var limit = new CancellationTokenSource(options.Value.RunNowTimeout, timeProvider);
            using var run = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, limit.Token);
            try
            {
                await RunPipelineAsync(request, archiveKey, started, limit, run.Token, stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                // Inside the lease, before the lock is released: a later run's StartRunAsync always comes after this, so
                // it can't clear a newer run's stage. Also on a throw, a timeout or shutdown.
                await EndRunAsync(request.Id, archiveKey).ConfigureAwait(false);
            }

            await ClearAsync(request, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task RunPipelineAsync(
        OfferSource request, string archiveKey, long started, CancellationTokenSource limit, CancellationToken runToken, CancellationToken stoppingToken)
    {
        try
        {
            var summary = await pipeline.RunAsync(
                timeProvider.GetUtcNow(), new PipelineRunOptions(Preview: true) { ManagedSourceKey = archiveKey }, runToken).ConfigureAwait(false);
            var durationMs = DurationMs(started);
            LogRunFinished(logger, request.Id, durationMs, summary.TotalCostUsd);
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown: the request stays for the next start and no result is recorded.
            throw;
        }
        catch (Exception exception)
        {
            var timedOut = limit.IsCancellationRequested;
            var reason = timedOut ? RunNowTimeoutReason : RunNowFailedReason;
            var durationMs = DurationMs(started);

            // Not on the linked token, which a timeout has cancelled: the row must leave 'Running…' either way. The offers
            // saved that ingestion wrote stay: the store writes OffersSaved as given.
            var saved = (await WithStoreAsync(store => store.FindAsync(request.Id, CancellationToken.None)).ConfigureAwait(false)) is { } row
                && string.Equals(row.ArchiveKey, archiveKey, StringComparison.Ordinal) ? row.OffersSaved : null;
            var result = new OfferSourceFetchResult(timeProvider.GetUtcNow().ToUniversalTime(), OfferSourceFetchStatus.Failed, 0, reason) { OffersSaved = saved };
            await WithStoreAsync(store => store.RecordFetchResultAsync(archiveKey, result, CancellationToken.None)).ConfigureAwait(false);
            if (timedOut)
            {
                LogRunTimedOut(logger, request.Id, durationMs, reason);
            }
            else
            {
                LogRunThrew(logger, request.Id, durationMs, reason, exception.GetType().Name);
            }
        }
    }

    /// <summary>Ends the source's run on its row (no active stage, counts kept); a failure is logged by id and exception type.</summary>
    private async Task EndRunAsync(long sourceId, string archiveKey)
    {
        try
        {
            await WithStoreAsync(store => store.EndRunAsync(archiveKey, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogEndRunFailed(logger, sourceId, exception.GetType().Name);
        }
    }

    private long DurationMs(long started) => (long)timeProvider.GetElapsedTime(started).TotalMilliseconds;

    private Task<bool> ClearAsync(OfferSource request, CancellationToken cancellationToken) =>
        WithStoreAsync(store => store.ClearRunRequestAsync(request.Id, request.ArchiveKey, cancellationToken));

    private async Task<T> WithStoreAsync<T>(Func<OfferSourceStore, Task<T>> action)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await action(scope.ServiceProvider.GetRequiredService<OfferSourceStore>()).ConfigureAwait(false);
        }
    }

    private async Task WithStoreAsync(Func<OfferSourceStore, Task> action)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            await action(scope.ServiceProvider.GetRequiredService<OfferSourceStore>()).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Run-now of source {SourceId} refused: {Reason}")]
    private static partial void LogRefusedWhilePaused(ILogger logger, long sourceId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run-now of source {SourceId} skipped: the source is disabled")]
    private static partial void LogSkippedDisabled(ILogger logger, long sourceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run-now of source {SourceId} skipped: the source's kind is retired")]
    private static partial void LogSkippedRetired(ILogger logger, long sourceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run-now of source {SourceId} started")]
    private static partial void LogRunStarted(ILogger logger, long sourceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run-now of source {SourceId} finished in {DurationMs} ms; cost {CostUsd} USD")]
    private static partial void LogRunFinished(ILogger logger, long sourceId, long durationMs, decimal costUsd);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run-now of source {SourceId} failed after {DurationMs} ms: {Reason}")]
    private static partial void LogRunTimedOut(ILogger logger, long sourceId, long durationMs, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run-now of source {SourceId} failed after {DurationMs} ms: {Reason} ({ExceptionType})")]
    private static partial void LogRunThrew(ILogger logger, long sourceId, long durationMs, string reason, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run-now of source {SourceId} could not end its run progress ({ExceptionType})")]
    private static partial void LogEndRunFailed(ILogger logger, long sourceId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run-now of source {SourceId} failed ({ExceptionType})")]
    private static partial void LogRunFailed(ILogger logger, long sourceId, string exceptionType);

    // A Warning: the next poll tries again a minute later.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Run-now requests could not be read ({ExceptionType}); trying again at the next poll")]
    private static partial void LogPollFailed(ILogger logger, string exceptionType);
}
