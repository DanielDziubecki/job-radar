using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Database;

/// <summary>
/// Checks that the database accepts a connection and answers <c>SELECT 1</c> within the timeout.
/// A failure is reported with a fixed description and no exception: driver exceptions can carry
/// the host, port or connection string, and the result is logged and serialized by the host.
/// </summary>
public sealed partial class DatabaseHealthCheck(
    IDbConnectionFactory connectionFactory,
    IOptions<DatabaseHealthCheckOptions> options,
    ILogger<DatabaseHealthCheck> logger) : IHealthCheck
{
    /// <summary>The description of an unhealthy result.</summary>
    public const string UnhealthyDescription = "Database unreachable.";

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Value.Timeout);
        try
        {
            await ProbeAsync(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            return HealthCheckResult.Healthy();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Only the type name: the message may contain connection details.
            LogUnhealthy(logger, exception.GetType().Name);
            return HealthCheckResult.Unhealthy(UnhealthyDescription);
        }
    }

    private async Task ProbeAsync(CancellationToken cancellationToken)
    {
        var connection = await connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT 1";
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Database health check failed ({ExceptionType})")]
    private static partial void LogUnhealthy(ILogger logger, string exceptionType);
}
