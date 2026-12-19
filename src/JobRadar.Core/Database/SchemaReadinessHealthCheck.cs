using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Database;

/// <summary>
/// Schema readiness: healthy once every migration compiled into this build (<see cref="OfferDbContext"/>) has a row in
/// <c>__EFMigrationsHistory</c>. Extra applied migrations this build doesn't know (a newer, expand-only schema) are
/// fine. The first healthy result is kept for the life of the instance (register it as a singleton); an unhealthy one
/// is never kept, so the check turns healthy without a restart once the worker's <c>migrate</c> has run.
/// A failure has a fixed description, no exception and no data, and logs at most an exception type or a count:
/// never a migration id, a table name, SQL or a driver message.
/// </summary>
public sealed partial class SchemaReadinessHealthCheck : IHealthCheck
{
    /// <summary>The description of an unhealthy result.</summary>
    public const string UnhealthyDescription = "Database schema not ready.";

    private const string HistoryQuery = "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\"";

    private static readonly Lazy<IReadOnlyCollection<string>> Compiled = new(ReadCompiledMigrationIds);

    private readonly IDbConnectionFactory _connectionFactory;
    private readonly IOptions<DatabaseHealthCheckOptions> _options;
    private readonly ILogger<SchemaReadinessHealthCheck> _logger;
    private readonly IReadOnlyCollection<string> _required;
    private volatile bool _ready;

    /// <summary>Creates a check that requires the given migration ids, by default <see cref="CompiledMigrationIds"/>.</summary>
    public SchemaReadinessHealthCheck(
        IDbConnectionFactory connectionFactory,
        IOptions<DatabaseHealthCheckOptions> options,
        ILogger<SchemaReadinessHealthCheck> logger,
        IReadOnlyCollection<string>? requiredMigrationIds = null)
    {
        _connectionFactory = connectionFactory;
        _options = options;
        _logger = logger;
        _required = requiredMigrationIds ?? CompiledMigrationIds;
    }

    /// <summary>The ids of the migrations compiled into this build for <see cref="OfferDbContext"/>.</summary>
    public static IReadOnlyCollection<string> CompiledMigrationIds => Compiled.Value;

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (_ready)
        {
            return HealthCheckResult.Healthy();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Value.Timeout);
        try
        {
            var applied = await ReadAppliedAsync(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            var missing = _required.Count(id => !applied.Contains(id));
            if (missing > 0)
            {
                LogPending(_logger, missing);
                return HealthCheckResult.Unhealthy(UnhealthyDescription);
            }

            _ready = true;
            return HealthCheckResult.Healthy();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Only the type name: the message may name the table, the SQL or connection details.
            LogFailed(_logger, exception.GetType().Name);
            return HealthCheckResult.Unhealthy(UnhealthyDescription);
        }
    }

    private async Task<HashSet<string>> ReadAppliedAsync(CancellationToken cancellationToken)
    {
        var applied = new HashSet<string>(StringComparer.Ordinal);
        var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = HistoryQuery;
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        applied.Add(reader.GetString(0));
                    }
                }
            }
        }

        return applied;
    }

    private static string[] ReadCompiledMigrationIds()
    {
        // No connection string: reading the migrations assembly never connects.
        using var context = new OfferDbContext(new DbContextOptionsBuilder<OfferDbContext>().UseNpgsql().Options);
        return [.. context.GetService<IMigrationsAssembly>().Migrations.Keys];
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Database schema check failed ({ExceptionType})")]
    private static partial void LogFailed(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Database schema not ready: {MissingCount} migration(s) pending")]
    private static partial void LogPending(ILogger logger, int missingCount);
}
