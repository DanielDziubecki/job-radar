using JobRadar.Core.PrivateData;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Ranking;

/// <summary>Registers the ranking options (validated on start) and the ranking job.</summary>
public static class RankingServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="RankingOptions"/> from the <c>Ranking</c> section and adds <see cref="IRankingJob"/>. The job
    /// needs the <see cref="Storage.OfferDbContext"/>, the profile (<see cref="Profile.IProfileProvider"/> and
    /// <see cref="Profile.ProfileFile"/>) and the <c>IChatClient</c> keyed <see cref="Llm.LlmSteps.Ranking"/>,
    /// registered by the database, profile and LLM registrations, and the <see cref="PrivateDataGuard"/>, added here
    /// unless registered (it needs the host's configuration and environment). Nothing schedules it here.
    /// </summary>
    public static IServiceCollection AddJobRadarRanking(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IValidateOptions<RankingOptions>, RankingOptionsValidator>();
        services.AddOptions<RankingOptions>()
            .Bind(configuration.GetSection(RankingOptions.SectionName))
            .ValidateOnStart();
        services.AddJobRadarPrivateDataGuard();
        services.TryAddSingleton<IRankingJob, RankingJob>();
        return services;
    }
}
