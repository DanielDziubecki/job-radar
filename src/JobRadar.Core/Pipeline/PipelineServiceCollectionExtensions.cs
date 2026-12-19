using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Pipeline;

/// <summary>Registers the pipeline options (validated on start) and the daily pipeline.</summary>
public static class PipelineServiceCollectionExtensions
{
    /// <summary>
    /// Reads <see cref="PipelineOptions"/> from the <c>Pipeline</c> section and adds <see cref="IDailyPipeline"/>. The
    /// pipeline needs every stage's job, the digest composer and an <see cref="Digest.IDigestSender"/>, registered by
    /// their own registrations. Scheduling it is the worker's job.
    /// </summary>
    public static IServiceCollection AddJobRadarPipeline(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddJobRadarPipelineOptions(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IDailyPipeline, DailyPipeline>();
        return services;
    }

    /// <summary>
    /// Reads <see cref="PipelineOptions"/> from the <c>Pipeline</c> section, validated on start. The API uses it for
    /// <see cref="PipelineOptions.TimeZone"/>, the zone the digest pages show dates in. Safe to call more than once.
    /// </summary>
    public static IServiceCollection AddJobRadarPipelineOptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PipelineOptions>, PipelineOptionsValidator>());
        services.AddOptions<PipelineOptions>()
            .Configure(options => PipelineOptions.Read(configuration, options))
            .ValidateOnStart();
        return services;
    }
}
