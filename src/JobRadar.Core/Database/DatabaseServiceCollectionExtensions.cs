using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JobRadar.Core.Database;

/// <summary>Registers the database connection factory, its health check and the offer storage.</summary>
public static class DatabaseServiceCollectionExtensions
{
    /// <summary>The name of the database health check in <c>/health</c>.</summary>
    public const string HealthCheckName = "database";

    /// <summary>
    /// Adds <see cref="IDbConnectionFactory"/> (Npgsql), the <c>database</c> health check,
    /// <see cref="OfferDbContext"/> and <see cref="RawOfferStore"/> (also as <see cref="IRawOfferStore"/>), all on <c>ConnectionStrings:JobRadar</c>.
    /// Nothing here applies migrations; that is the worker's explicit <c>migrate</c> command.
    /// </summary>
    public static IServiceCollection AddJobRadarDatabase(this IServiceCollection services)
    {
        services.AddSingleton<IDbConnectionFactory, NpgsqlConnectionFactory>();
        services.AddOptions<DatabaseHealthCheckOptions>();
        services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>(HealthCheckName, failureStatus: HealthStatus.Unhealthy);

        // The connection string is read when a context is first resolved, so a missing one fails
        // the caller, not the host's startup.
        services.AddDbContext<OfferDbContext>((provider, options) =>
        {
            var connectionString = provider.GetRequiredService<IConfiguration>()
                .GetConnectionString(NpgsqlConnectionFactory.ConnectionStringName);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException($"ConnectionStrings:{NpgsqlConnectionFactory.ConnectionStringName} is not configured.");
            }

            options.UseNpgsql(connectionString);
        });
        services.AddScoped<RawOfferStore>();
        services.AddScoped<IRawOfferStore>(provider => provider.GetRequiredService<RawOfferStore>());
        return services;
    }
}
