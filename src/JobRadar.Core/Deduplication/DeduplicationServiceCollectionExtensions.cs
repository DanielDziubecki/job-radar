using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Core.Deduplication;

/// <summary>Registers deduplication pass 1.</summary>
public static class DeduplicationServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="IDeduplicationJob"/>. The job needs the <see cref="Storage.OfferDbContext"/>, registered by the
    /// database registration. Nothing schedules it here.
    /// </summary>
    public static IServiceCollection AddJobRadarDeduplication(this IServiceCollection services)
    {
        services.TryAddSingleton<IDeduplicationJob, DeduplicationJob>();
        return services;
    }
}
