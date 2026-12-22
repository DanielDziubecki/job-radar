using JobRadar.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Core.Market;

/// <summary>Registers the market question service the /ask page posts to.</summary>
public static class MarketServiceCollectionExtensions
{
    /// <summary>
    /// Adds the real <see cref="IMarketQuestionService"/> (#130) with everything it needs: the database, the LLM
    /// clients (AddJobRadarLlm), the prompts and the workflow (<see cref="AddJobRadarMarketWorkflow"/>). Nothing fails
    /// at startup for a missing key or model: a question fails later with <see cref="LlmNotConfiguredException"/>.
    /// The host adds its own telemetry. Call once per host.
    /// </summary>
    public static IServiceCollection AddJobRadarMarketQuestions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddJobRadarLlm(configuration);
        services.AddJobRadarPrompts(configuration);
        return services.AddJobRadarMarketWorkflow(configuration);
    }

    /// <summary>
    /// Adds the real market-question workflow (#129): binds <see cref="MarketOptions"/> from the <c>Market</c> section,
    /// adds the hybrid retriever, registers <see cref="MarketAggregates"/> and <see cref="MarketQuestionService"/> as
    /// scoped (they use the scoped OfferDbContext) and replaces any existing <see cref="IMarketQuestionService"/>. It
    /// needs AddJobRadarDatabase, AddJobRadarLlm (the keyed market-step chat clients) and AddJobRadarPrompts.
    /// </summary>
    public static IServiceCollection AddJobRadarMarketWorkflow(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<MarketOptions>().Bind(configuration.GetSection(MarketOptions.SectionName));
        services.AddJobRadarHybridRetriever();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<MarketAggregates>();
        services.TryAddSingleton(provider => new MarketStepClients(
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.MarketClassify),
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.MarketFilters),
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.MarketRerank),
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.MarketAnswer)));
        services.RemoveAll<IMarketQuestionService>();
        services.AddScoped<IMarketQuestionService, MarketQuestionService>();
        return services;
    }
}
