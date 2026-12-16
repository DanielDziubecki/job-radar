using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Deduplication;

/// <summary>Registers deduplication (pass 1: exact keys, pass 2: embedding similarity).</summary>
public static class DeduplicationServiceCollectionExtensions
{
    /// <summary>
    /// Reads <see cref="DeduplicationOptions"/> from the <c>Deduplication</c> section (validated on start) and adds
    /// <see cref="IDeduplicationJob"/>. The job needs the <see cref="Storage.OfferDbContext"/>, the
    /// <see cref="Llm.LlmOptions"/> and the embedding generator, registered by the database and LLM registrations.
    /// Nothing schedules it here.
    /// </summary>
    public static IServiceCollection AddJobRadarDeduplication(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IValidateOptions<DeduplicationOptions>, DeduplicationOptionsValidator>();
        // The raw values are parsed here rather than bound, so a malformed number fails validation naming the setting.
        services.AddOptions<DeduplicationOptions>()
            .Configure(options => options.Similarity.Apply(
                configuration[DeduplicationOptions.ThresholdSetting],
                configuration[DeduplicationOptions.WindowDaysSetting]))
            .ValidateOnStart();
        services.TryAddSingleton<IDeduplicationJob, DeduplicationJob>();
        return services;
    }
}
