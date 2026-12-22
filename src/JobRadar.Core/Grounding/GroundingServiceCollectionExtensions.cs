using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Core.Grounding;

/// <summary>Registers the material retriever of the application helper (#139).</summary>
public static class GroundingServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="IMaterialRetriever"/> (scoped). It needs the <see cref="Storage.OfferDbContext"/> from
    /// AddJobRadarDatabase, the <see cref="Llm.LlmOptions"/> and the embedding generator from AddJobRadarLlm, and the
    /// <see cref="PrivateData.PrivateDataGuard"/>. Nothing wires it into a host yet (that is #140). Safe to call more
    /// than once.
    /// </summary>
    public static IServiceCollection AddJobRadarMaterialRetriever(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<IMaterialRetriever, MaterialRetriever>();
        return services;
    }
}
