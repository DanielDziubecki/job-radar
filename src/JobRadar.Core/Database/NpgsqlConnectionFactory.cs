using System.Data.Common;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace JobRadar.Core.Database;

/// <summary>
/// Opens Npgsql connections using <c>ConnectionStrings:JobRadar</c>. The data source is built on
/// first use, so a missing or invalid connection string fails the caller (e.g. the health check),
/// not the host's startup.
/// </summary>
public sealed class NpgsqlConnectionFactory : IDbConnectionFactory, IAsyncDisposable
{
    /// <summary>The configuration key of the connection string.</summary>
    public const string ConnectionStringName = "JobRadar";

    private readonly Lazy<NpgsqlDataSource> _dataSource;

    public NpgsqlConnectionFactory(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _dataSource = new Lazy<NpgsqlDataSource>(() =>
        {
            var connectionString = configuration.GetConnectionString(ConnectionStringName);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException($"ConnectionStrings:{ConnectionStringName} is not configured.");
            }

            return NpgsqlDataSource.Create(connectionString);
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
