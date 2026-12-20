using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Core.Market;

/// <summary>Registers the market question service the /ask page posts to.</summary>
public static class MarketServiceCollectionExtensions
{
    /// <summary>
    /// Adds the walking-skeleton <see cref="IMarketQuestionService"/>: the fake that always answers NotEnoughData
    /// (#125). The real workflow (#129) replaces the registration. Safe to call more than once.
    /// </summary>
    public static IServiceCollection AddJobRadarMarketQuestions(this IServiceCollection services)
    {
        services.TryAddSingleton<IMarketQuestionService, NotEnoughDataMarketQuestionService>();
        return services;
    }
}
