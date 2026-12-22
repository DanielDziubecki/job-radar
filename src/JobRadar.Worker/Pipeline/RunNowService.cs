using JobRadar.Core.Database;
using JobRadar.Core.Pipeline;
using JobRadar.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Pipeline;

/// <summary>
/// Runs the sources the owner asked to run now (<c>offer_sources.run_requested_at</c>, set by 'Run now' on /sources).
/// Every <see cref="PollInterval"/> it lists the pending requests, oldest first, and handles each under the run lock
/// (<see cref="IPipelineRunGate"/>, shared with the daily schedule and <c>run-pipeline</c>), waiting as long as another
/// run holds it. While the scheduler is paused the request ends as a Failed fetch with <see cref="SchedulerPausedReason"/>;
/// a disabled source is only cleared; otherwise <see cref="IDailyPipeline"/> runs as a preview limited to that source
/// (<see cref="PipelineRunOptions.ManagedSourceKey"/>), so no digest is recorded and Ingestion records the fetch result.
/// The request is then cleared for the archive key that was handled, so a request for a source replaced meanwhile stays
/// for the next poll. A run-now never records a scheduled run start. A worker with no database connection string has no
/// requests to read and does not poll. Logs carry ids, reason codes and exception types only.
/// </summary>
public sealed partial class RunNowService(
    IDailyPipeline pipeline,
    IPipelineRunGate gate,
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<RunNowService> logger) : BackgroundService
{
    /// <summary>How often pending run requests are looked for.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    /// <summary>The failure reason recorded on a source whose run-now was refused because the scheduler is paused.</summary>
    public const string SchedulerPausedReason = "scheduler_paused";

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
                // One failed request must not stop the others or the worker.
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

            try
            {
                var summary = await pipeline.RunAsync(
                    timeProvider.GetUtcNow(), new PipelineRunOptions(Preview: true) { ManagedSourceKey = archiveKey }, stoppingToken).ConfigureAwait(false);
                LogRunFinished(logger, request.Id, summary.TotalCostUsd);
            }
            finally
            {
                if (!stoppingToken.IsCancellationRequested)
                {
                    await ClearAsync(request, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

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

    [LoggerMessage(Level = LogLevel.Information, Message = "Run-now of source {SourceId} finished; cost {CostUsd} USD")]
    private static partial void LogRunFinished(ILogger logger, long sourceId, decimal costUsd);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run-now of source {SourceId} failed ({ExceptionType})")]
    private static partial void LogRunFailed(ILogger logger, long sourceId, string exceptionType);

    // A Warning: the next poll tries again a minute later.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Run-now requests could not be read ({ExceptionType}); trying again at the next poll")]
    private static partial void LogPollFailed(ILogger logger, string exceptionType);
}
