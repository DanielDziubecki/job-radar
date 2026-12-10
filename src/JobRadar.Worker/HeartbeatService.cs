using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker;

/// <summary>No-op scheduled job: logs a heartbeat once per <see cref="WorkerOptions.HeartbeatInterval"/>.</summary>
public sealed partial class HeartbeatService(
    IOptions<WorkerOptions> options,
    TimeProvider timeProvider,
    ILogger<HeartbeatService> logger) : BackgroundService
{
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
                var now = timeProvider.GetUtcNow();
                LogHeartbeat(logger, now);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown requested: leave quietly.
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker heartbeat at {Timestamp}")]
    private static partial void LogHeartbeat(ILogger logger, DateTimeOffset timestamp);
}
