using System.Data.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace JobRadar.Core.Database;

/// <summary>
/// Opens Npgsql connections using <c>ConnectionStrings:JobRadar</c>. The data source is built on
/// first use, so a missing or invalid connection string fails the caller (e.g. the health check),
/// not the host's startup. The driver logs through the host's logger factory (so its command and connection logs
/// reach the same content-free sinks as everything else), and parameter logging is explicitly off: a bound value
/// can be profile or CV text, and must never reach any log provider.
/// </summary>
public sealed class NpgsqlConnectionFactory : IDbConnectionFactory, IAsyncDisposable
{
    /// <summary>The configuration key of the connection string.</summary>
    public const string ConnectionStringName = "JobRadar";

    private readonly Lazy<NpgsqlDataSource> _dataSource;

    public NpgsqlConnectionFactory(IConfiguration configuration, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _dataSource = new Lazy<NpgsqlDataSource>(() =>
        {
            var connectionString = configuration.GetConnectionString(ConnectionStringName);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException($"ConnectionStrings:{ConnectionStringName} is not configured.");
            }

            var builder = new NpgsqlDataSourceBuilder(connectionString);
            if (loggerFactory is not null)
            {
                builder.UseLoggerFactory(loggerFactory);
            }

            return builder.EnableParameterLogging(false).Build();
        });
    }

    /// <inheritdoc />
    public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
        await _dataSource.Value.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_dataSource.IsValueCreated)
        {
            await _dataSource.Value.DisposeAsync().ConfigureAwait(false);
        }
    }
}
