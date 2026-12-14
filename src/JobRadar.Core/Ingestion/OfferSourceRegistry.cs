using Microsoft.Extensions.Options;

namespace JobRadar.Core.Ingestion;

/// <summary>Turns the configured sources into <see cref="IOfferSource"/> instances; disabled sources are never created.</summary>
public sealed class OfferSourceRegistry(IOptions<IngestionOptions> options, IEnumerable<IOfferSourceFactory> factories)
{
    /// <summary>
    /// Creates every enabled source, in ordinal name order, each with the global user agent and its own
    /// rate limit, cadence and directory.
    /// </summary>
    public IReadOnlyList<IOfferSource> CreateEnabledSources()
    {
        var settings = options.Value;
        var byKind = factories.ToDictionary(f => f.Kind, StringComparer.OrdinalIgnoreCase);
        var sources = new List<IOfferSource>();
        foreach (var (name, source) in settings.Sources.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (!source.Enabled)
            {
                continue;
            }

            if (source.Kind is null || !byKind.TryGetValue(source.Kind, out var factory))
            {
                throw new InvalidOperationException($"{IngestionOptions.SectionName}:{nameof(IngestionOptions.Sources)}:{name}:{nameof(OfferSourceOptions.Kind)} names no known source kind.");
            }

            sources.Add(factory.Create(new OfferSourceSettings(
                name,
                factory.Kind,
                settings.UserAgent ?? string.Empty,
                source.RateLimit,
                source.Cadence,
                source.Directory)));
        }

        return sources;
    }
}
