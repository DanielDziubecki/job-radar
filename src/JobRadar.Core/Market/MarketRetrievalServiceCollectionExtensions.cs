using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Core.Market;

/// <summary>Registers the hybrid retriever of the market-question workflow (#127).</summary>
public static class MarketRetrievalServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="IHybridRetriever"/>. It needs the <see cref="Storage.OfferDbContext"/> from
    /// AddJobRadarDatabase, the <see cref="Llm.LlmOptions"/> and the embedding generator from AddJobRadarLlm.
    /// Nothing wires it to /Ask here (that is #130). Safe to call more than once.
    /// </summary>
    public static IServiceCollection AddJobRadarHybridRetriever(this IServiceCollection services)
    {
        services.TryAddScoped<IHybridRetriever, HybridRetriever>();
        return services;
    }
}
