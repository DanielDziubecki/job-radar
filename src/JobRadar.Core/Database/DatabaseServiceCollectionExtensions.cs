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

    /// <summary>The name of the schema readiness health check in the API's <c>/health</c>.</summary>
    public const string SchemaHealthCheckName = "schema";

    /// <summary>
    /// Adds the <c>schema</c> readiness check (<see cref="SchemaReadinessHealthCheck"/>) for the API: unhealthy until
    /// every migration compiled into this build is applied. One instance per host, so a healthy result stays cached.
    /// Call after <see cref="AddJobRadarDatabase"/>. The worker doesn't use it: its <c>migrate</c> applies the schema.
    /// </summary>
    public static IServiceCollection AddJobRadarSchemaReadiness(this IServiceCollection services)
    {
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<SchemaReadinessHealthCheck>(
            provider, SchemaReadinessHealthCheck.CompiledMigrationIds));
        services.AddHealthChecks().Add(new HealthCheckRegistration(
            SchemaHealthCheckName,
            provider => provider.GetRequiredService<SchemaReadinessHealthCheck>(),
            HealthStatus.Unhealthy,
            tags: null));
        return services;
    }

    /// <summary>
    /// Adds <see cref="IDbConnectionFactory"/> (Npgsql), the <c>database</c> health check,
    /// <see cref="OfferDbContext"/>, <see cref="RawOfferStore"/> (also as <see cref="IRawOfferStore"/>) , <see cref="OfferSourceStore"/> and <see cref="AppSettingsStore"/>, all on <c>ConnectionStrings:JobRadar</c>.
    /// Nothing here applies migrations; that is the worker's explicit <c>migrate</c> command.
    /// The connection factory is the health checks' own, with no driver logging (see <see cref="NpgsqlConnectionFactory"/>).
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
        services.AddScoped<OfferSourceStore>();
        services.AddScoped<AppSettingsStore>();
        return services;
    }
}
