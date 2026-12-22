using JobRadar.Core.Pipeline;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Pipeline;

/// <summary>
/// The worker's only job scheduler: runs <see cref="IDailyPipeline"/> once a day at <see cref="PipelineOptions.RunAt"/>
/// in <see cref="PipelineOptions.TimeZone"/>, never at startup, one run at a time. Each run gets the deadline instant
/// (<see cref="PipelineOptions.Deadline"/> on the run's local date, or the next one when it is not later than RunAt).
/// A run that throws is logged at Error and the schedule goes on; a run that overruns the next RunAt is not caught up.
/// Each due run first takes the run lock (<see cref="IPipelineRunGate"/>, shared with <c>run-pipeline</c>), waiting as long
/// as another run holds it, records its start for <c>scheduler status</c>, then reads the paused flag: while the scheduler
/// is paused the run is skipped and logged at Information, and the pipeline is not called.
/// </summary>
public sealed partial class PipelineHostedService(
    IDailyPipeline pipeline,
    IPipelineRunGate gate,
    IOptions<PipelineOptions> options,
    TimeProvider timeProvider,
    ILogger<PipelineHostedService> logger) : BackgroundService
{
    private ScheduledRun _next;
    private TimeZoneInfo? _zone;

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Computed before the host reports started, so the first run is the first RunAt after startup.
        _zone = options.Value.ResolveTimeZone();
        _next = DailySchedule.NextRun(timeProvider.GetUtcNow(), options.Value.RunAt, _zone);
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var zone = _zone ?? throw new InvalidOperationException("The pipeline schedule was not started.");
        var settings = options.Value;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var scheduled = _next;
                var runAt = scheduled.Instant;
                // Waits again if the timer fired early, so a run never starts before its RunAt.
                for (var wait = runAt - timeProvider.GetUtcNow(); wait > TimeSpan.Zero; wait = runAt - timeProvider.GetUtcNow())
                {
                    await Task.Delay(wait, timeProvider, stoppingToken).ConfigureAwait(false);
                }

                // From the scheduled local date, not the instant: a clock change can push the run into the next day.
                var deadline = DailySchedule.Deadline(scheduled.Date, settings.RunAt, settings.Deadline, zone);
                await RunOnceAsync(deadline, stoppingToken).ConfigureAwait(false);

                // The next RunAt strictly after this one and after now: an overrun is not caught up.
                var after = timeProvider.GetUtcNow() > runAt ? timeProvider.GetUtcNow() : runAt;
                _next = DailySchedule.NextRun(after, settings.RunAt, zone);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown requested: leave quietly.
        }
    }

    private async Task RunOnceAsync(DateTimeOffset deadline, CancellationToken stoppingToken)
    {
        try
        {
            var lease = await gate.AcquireAsync(stoppingToken).ConfigureAwait(false);
            await using (lease.ConfigureAwait(false))
            {
                // Recorded before the paused flag is read: even a due run skipped while paused is scheduled activity,
                // and the staging check (#72) compares this instant to prove no scheduled run happened during it.
                await gate.RecordScheduledRunStartAsync(timeProvider.GetUtcNow(), stoppingToken).ConfigureAwait(false);
                if (await gate.IsPausedAsync(stoppingToken).ConfigureAwait(false))
                {
                    LogSkippedWhilePaused(logger, deadline);
                    return;
                }

                await pipeline.RunAsync(deadline, new PipelineRunOptions { IncludeManagedSources = true }, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            // One failed run must not stop the schedule or the worker.
            LogRunFailed(logger, exception.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled pipeline run skipped: the scheduler is paused (deadline {Deadline})")]
    private static partial void LogSkippedWhilePaused(ILogger logger, DateTimeOffset deadline);

    [LoggerMessage(Level = LogLevel.Error, Message = "Daily pipeline run failed ({ExceptionType})")]
    private static partial void LogRunFailed(ILogger logger, string exceptionType);
}

/// <summary>A scheduled run: the local date it belongs to and the instant it starts.</summary>
/// <param name="Date">The local date whose RunAt this run is, even when a clock change moved it into the next day.</param>
/// <param name="Instant">When the run starts.</param>
internal readonly record struct ScheduledRun(DateOnly Date, DateTimeOffset Instant);

/// <summary>Turns a local time of day in a time zone into instants, across clock changes.</summary>
internal static class DailySchedule
{
    /// <summary>
    /// The first run strictly after <paramref name="after"/> at local time <paramref name="runAt"/>, with the local
    /// date it was scheduled for.
    /// </summary>
    public static ScheduledRun NextRun(DateTimeOffset after, TimeSpan runAt, TimeZoneInfo zone)
    {
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(after, zone).DateTime);
        for (var day = localDate.AddDays(-1); ; day = day.AddDays(1))
        {
            var candidate = Instant(day, runAt, zone);
            if (candidate > after)
            {
                return new ScheduledRun(day, candidate);
            }
        }
    }

    /// <summary>
    /// The deadline of the run scheduled for local <paramref name="runDate"/>: <paramref name="deadline"/> on that
    /// date when it is later than <paramref name="runAt"/>, otherwise on the next local date.
    /// </summary>
    public static DateTimeOffset Deadline(DateOnly runDate, TimeSpan runAt, TimeSpan deadline, TimeZoneInfo zone)
    {
        return Instant(deadline > runAt ? runDate : runDate.AddDays(1), deadline, zone);
    }

    /// <summary>
    /// The instant of <paramref name="time"/> on local <paramref name="date"/>: a skipped local time moves to the
    /// first valid instant after the gap (the clock change itself), and a repeated one takes its first occurrence.
    /// </summary>
    public static DateTimeOffset Instant(DateOnly date, TimeSpan time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.FromTimeSpan(time), DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            return ClockChangeBefore(local, zone);
        }

        if (zone.IsAmbiguousTime(local))
        {
            // The first occurrence has the larger offset (the one in force before the clocks go back).
            return new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max()).ToUniversalTime();
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    /// <summary>
    /// The exact instant of the clock change that skipped <paramref name="invalidLocal"/>: the first instant whose
    /// offset differs from the one in force before the gap, whatever the seconds of the skipped time.
    /// </summary>
    private static DateTimeOffset ClockChangeBefore(DateTime invalidLocal, TimeZoneInfo zone)
    {
        // A valid local time before the gap gives the offset in force before the change.
        var before = invalidLocal;
        do
        {
            before = before.AddMinutes(-1);
        }
        while (zone.IsInvalidTime(before));

        var offsetBefore = zone.GetUtcOffset(before);

        // In UTC, the change lies after `before` (old offset) and at or before the skipped time read at the old
        // offset (already past the change). Bisect down to the tick.
        var low = new DateTimeOffset(before, offsetBefore).UtcTicks;
        var high = new DateTimeOffset(invalidLocal, offsetBefore).UtcTicks;
        while (high - low > 1)
        {
            var middle = low + ((high - low) / 2);
            if (zone.GetUtcOffset(new DateTime(middle, DateTimeKind.Utc)) == offsetBefore)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        return new DateTimeOffset(high, TimeSpan.Zero);
    }
}
