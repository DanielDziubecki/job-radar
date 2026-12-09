using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JobRadar.Core.Database;

/// <summary>Registers the database connection factory and its health check.</summary>
public static class DatabaseServiceCollectionExtensions
{
    /// <summary>The name of the database health check in <c>/health</c>.</summary>
    public const string HealthCheckName = "database";

    /// <summary>Adds <see cref="IDbConnectionFactory"/> (Npgsql) and the <c>database</c> health check.</summary>
    public static IServiceCollection AddJobRadarDatabase(this IServiceCollection services)
    {
        services.AddSingleton<IDbConnectionFactory, NpgsqlConnectionFactory>();
        services.AddOptions<DatabaseHealthCheckOptions>();
        services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>(HealthCheckName, failureStatus: HealthStatus.Unhealthy);
        return services;
    }
}
