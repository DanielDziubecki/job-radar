using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Ingestion;

/// <summary>Registers the ingestion options (validated on start), the source registry, adapters and job.</summary>
public static class IngestionServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="IngestionOptions"/> from the <c>Ingestion</c> section and adds the registry, the
    /// source factories and <see cref="IIngestionJob"/>. Saving needs an <see cref="IRawOfferStore"/>
    /// (the database registration provides one). The daily pipeline runs the job; nothing here schedules it.
    /// </summary>
    public static IServiceCollection AddJobRadarIngestion(this IServiceCollection services, IConfiguration configuration, bool fixtureOnly = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IValidateOptions<IngestionOptions>>(new IngestionOptionsValidator(fixtureOnly));
        services.AddOptions<IngestionOptions>()
            .Bind(configuration.GetSection(IngestionOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOfferSourceFactory, FixtureOfferSourceFactory>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOfferSourceFactory, RssOfferSourceFactory>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOfferSourceFactory, NoFluffJobsOfferSourceFactory>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOfferSourceFactory, JustJoinItOfferSourceFactory>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOfferSourceFactory, GenericBoardOfferSourceFactory>());
        services.TryAddSingleton<OfferSourceRegistry>();
        // One fetcher per source (PublicSourceFetcherFactory.Create), each resolving hosts through this resolver.
        services.TryAddSingleton<TelemetryHostResolver>();
        services.TryAddSingleton<PublicSourceFetcherFactory>();
        services.TryAddSingleton<IIngestionJob, IngestionJob>();
        return services;
    }
}
