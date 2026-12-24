using JobRadar.Core.Criteria;
using JobRadar.Core.Llm;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Extraction;

/// <summary>Registers the extraction options (validated on start) and the extraction job.</summary>
public static class ExtractionServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="ExtractionOptions"/> from the <c>Extraction</c> section and <see cref="CriteriaOptions"/> from
    /// <c>Criteria</c>, and adds <see cref="IExtractionJob"/>. The job resolves <see cref="ICriteriaJudge"/> (AddJobRadarLlm)
    /// only when a due offer's source has criteria to judge. The job needs the <see cref="Storage.OfferDbContext"/> and the <c>IChatClient</c> keyed
    /// <see cref="Llm.LlmSteps.Extraction"/>, registered by the database and LLM registrations. Nothing schedules it here.
    /// </summary>
    public static IServiceCollection AddJobRadarExtraction(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IValidateOptions<ExtractionOptions>, ExtractionOptionsValidator>();
        services.AddOptions<ExtractionOptions>()
            .Bind(configuration.GetSection(ExtractionOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<CriteriaOptions>, CriteriaOptionsValidator>();
        services.AddOptions<CriteriaOptions>()
            .Bind(configuration.GetSection(CriteriaOptions.SectionName))
            .ValidateOnStart();
        services.TryAddSingleton(new ExtractionCostBounds(configuration));
        services.TryAddSingleton<IExtractionJob, ExtractionJob>();
        services.AddJobRadarPrompts(configuration);
        return services;
    }
}
