using System.Data.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace JobRadar.Core.Database;

/// <summary>
/// Opens Npgsql connections using <c>ConnectionStrings:JobRadar</c>. The data source is built on
/// first use, so a missing or invalid connection string fails the caller (e.g. the health check),
/// not the host's startup.
/// <para>
/// The public constructor builds the API's data source, used by its <c>/health</c> checks, with no logger factory:
/// Npgsql's connection and command logs name the host, port, database and SQL, and a health probe logs nothing
/// through the driver. <see cref="WithDriverLogging"/> builds one that logs through the host's logger factory; the
/// scheduled worker (which serves no health endpoint) uses it. The worker's <c>migrate</c> host doesn't use this
/// factory at all: it migrates through EF Core's <c>OfferDbContext</c>. Parameter logging is explicitly off in both:
/// a bound value can be profile or CV text, and must never reach any log provider.
/// </para>
/// </summary>
public sealed class NpgsqlConnectionFactory : IDbConnectionFactory, IAsyncDisposable
{
    /// <summary>The configuration key of the connection string.</summary>
    public const string ConnectionStringName = "JobRadar";

    private readonly Lazy<NpgsqlDataSource> _dataSource;

    /// <summary>Creates a factory whose data source has no logger factory, so the driver logs nothing.</summary>
    public NpgsqlConnectionFactory(IConfiguration configuration)
        : this(configuration, loggerFactory: null)
    {
    }

    private NpgsqlConnectionFactory(IConfiguration configuration, ILoggerFactory? loggerFactory)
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

    /// <summary>
    /// Creates a factory whose driver logs through <paramref name="loggerFactory"/> (parameter logging still off).
    /// Not for a host whose health checks serve <c>/health</c>: those must log no connection details.
    /// </summary>
    public static NpgsqlConnectionFactory WithDriverLogging(IConfiguration configuration, ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        return new NpgsqlConnectionFactory(configuration, loggerFactory);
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
