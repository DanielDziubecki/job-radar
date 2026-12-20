using System.Globalization;
using JobRadar.Worker.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker;

/// <summary>
/// The <c>scheduler pause</c>, <c>scheduler resume</c> and <c>scheduler status</c> commands. Pause sets
/// <c>pipeline_scheduler.paused</c>, then takes and releases the run lock, waiting with no time limit, so it returns
/// only after a run in progress has ended; later due runs are skipped. Resume clears the flag. Status reports the
/// paused flag, whether a run holds the lock right now (probed without waiting) and the last due scheduled run's
/// start, as content-free key=value lines. Prints <c>scheduler=paused</c> or <c>scheduler=resumed</c>; exits 0,
/// 1 on an operational failure (exception type logged to stderr) and 2 on bad arguments.
/// </summary>
internal static partial class SchedulerCommand
{
    public const string Name = "scheduler";

    private const string LoggerCategory = "JobRadar.Worker." + nameof(SchedulerCommand);

    public static async Task<int> RunAsync(IServiceProvider services, string? action, TextWriter stdout, CancellationToken cancellationToken)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        if (action is not ("pause" or "resume" or "status"))
        {
            LogBadArguments(logger);
            await stdout.WriteLineAsync("refused=bad_arguments").ConfigureAwait(false);
            return 2;
        }

        try
        {
            var gate = services.GetRequiredService<IPipelineRunGate>();
            if (action == "pause")
            {
                await gate.SetPausedAsync(true, cancellationToken).ConfigureAwait(false);
                // Waits for a run that holds the lock: once we get it, no run is in progress and the next one sees the flag.
                var lease = await gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
                await lease.DisposeAsync().ConfigureAwait(false);
                LogPaused(logger);
                await stdout.WriteLineAsync("scheduler=paused").ConfigureAwait(false);
            }
            else if (action == "resume")
            {
                await gate.SetPausedAsync(false, cancellationToken).ConfigureAwait(false);
                LogResumed(logger);
                await stdout.WriteLineAsync("scheduler=resumed").ConfigureAwait(false);
            }
            else
            {
                var status = await gate.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                await stdout.WriteLineAsync("scheduler=" + (status.Paused ? "paused" : "running")).ConfigureAwait(false);
                await stdout.WriteLineAsync("run_in_progress=" + (status.RunInProgress ? "true" : "false")).ConfigureAwait(false);
                await stdout.WriteLineAsync("last_scheduled_run_start=" + (status.LastScheduledRunStart is { } last
                    ? last.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                    : "none")).ConfigureAwait(false);
            }

            return 0;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(logger, exception.GetType().Name);
            return 1;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "scheduler refused: invalid arguments (usage: scheduler pause|resume|status)")]
    private static partial void LogBadArguments(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduler paused; no run is in progress")]
    private static partial void LogPaused(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduler resumed")]
    private static partial void LogResumed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "scheduler command failed ({ExceptionType})")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}
