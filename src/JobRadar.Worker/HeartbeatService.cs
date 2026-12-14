using System.Diagnostics;
using System.Diagnostics.Metrics;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker;

/// <summary>
/// No-op scheduled job: logs a heartbeat once per <see cref="WorkerOptions.HeartbeatInterval"/>, inside a
/// <c>worker.heartbeat</c> span, and counts it on <c>jobradar.worker.heartbeats</c>.
/// </summary>
public sealed partial class HeartbeatService(
    IOptions<WorkerOptions> options,
    TimeProvider timeProvider,
    ILogger<HeartbeatService> logger) : BackgroundService
{
    /// <summary>The span name of one heartbeat.</summary>
    public const string ActivityName = "worker.heartbeat";

    /// <summary>The counter of heartbeats.</summary>
    public const string CounterName = "jobradar.worker.heartbeats";

    private static readonly Counter<long> Heartbeats =
        JobRadarActivitySources.Meter.CreateCounter<long>(CounterName, unit: "{heartbeat}", description: "Worker heartbeats.");

    private PeriodicTimer? _timer;

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Armed before the host reports started, so the schedule counts from startup.
        _timer = new PeriodicTimer(options.Value.HeartbeatInterval, timeProvider);
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _timer?.Dispose();
        base.Dispose();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var timer = _timer ?? throw new InvalidOperationException("The heartbeat timer was not started.");
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                Beat();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown requested: leave quietly.
        }
    }

    private void Beat()
    {
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(ActivityName);
        try
        {
            var now = timeProvider.GetUtcNow();
            LogHeartbeat(logger, now);
            Heartbeats.Add(1);
        }
        catch (Exception exception)
        {
            // Only the type name: the span may be exported, and messages can carry details.
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker heartbeat at {Timestamp}")]
    private static partial void LogHeartbeat(ILogger logger, DateTimeOffset timestamp);
}
