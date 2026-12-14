using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Ingestion;

/// <summary>Registers the ingestion options (validated on start), the source registry, the fixture source, the job and its hosted service.</summary>
public static class IngestionServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="IngestionOptions"/> from the <c>Ingestion</c> section and adds the registry, the
    /// fixture source factory, <see cref="IIngestionJob"/> and the <see cref="IngestionHostedService"/>. Saving needs an <see cref="IRawOfferStore"/>
    /// (the database registration provides one).
    /// </summary>
    public static IServiceCollection AddJobRadarIngestion(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IValidateOptions<IngestionOptions>, IngestionOptionsValidator>();
        services.AddOptions<IngestionOptions>()
            .Bind(configuration.GetSection(IngestionOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOfferSourceFactory, FixtureOfferSourceFactory>());
        services.TryAddSingleton<OfferSourceRegistry>();
        services.TryAddSingleton<IIngestionJob, IngestionJob>();
        services.AddHostedService<IngestionHostedService>();
        return services;
    }
}
