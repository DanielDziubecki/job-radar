using System.Globalization;
using JobRadar.Core.Storage;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// An enabled source as configured: its name and the settings it will get. <see cref="Create"/> builds the
/// source, which may throw (e.g. an unknown kind or a failing factory); callers treat that as the source failing.
/// </summary>
public sealed class ConfiguredSource
{
    private readonly IOfferSourceFactory? _factory;
    private readonly string? _kind;

    internal ConfiguredSource(string name, string? kind, IOfferSourceFactory? factory, Func<string, OfferSourceSettings> settings, string? managedLogName = null)
    {
        Name = name;
        ManagedLogName = managedLogName;
        _kind = kind;
        _factory = factory;
        Settings = factory is null ? null : settings(factory.Kind);
    }

    /// <summary>The configured source name or managed archive key, stored as the raw offer's source.</summary>
    public string Name { get; }

    /// <summary>The kind as stored or configured (may name no known kind).</summary>
    internal string? Kind => _kind;

    // Managed source names are private. Only this run-local alias may reach adapters, summaries and logs.
    internal string? ManagedLogName { get; }

    /// <summary>The settings the source will be created with; null when no factory matches its kind.</summary>
    public OfferSourceSettings? Settings { get; }

    /// <summary>Creates the source through its kind's factory.</summary>
    public IOfferSource Create()
    {
        if (_factory is null || Settings is null)
        {
            throw new InvalidOperationException($"{IngestionOptions.SectionName}:{nameof(IngestionOptions.Sources)}:{Name}:{nameof(OfferSourceOptions.Kind)} '{_kind}' names no known source kind.");
        }

        return _factory.Create(Settings);
    }
}

/// <summary>Lists the configured sources that are enabled; disabled sources are never listed or created.</summary>
public sealed class OfferSourceRegistry(IOptions<IngestionOptions> options, IEnumerable<IOfferSourceFactory> factories)
{
    /// <summary>
    /// Every enabled source, in ordinal name order, each with the global user agent and its own rate limit,
    /// cadence and reader-specific settings. Nothing is constructed until <see cref="ConfiguredSource.Create"/> is called.
    /// </summary>
    public IReadOnlyList<ConfiguredSource> GetEnabledSources()
    {
        var settings = options.Value;
        var byKind = factories.ToDictionary(f => f.Kind, StringComparer.OrdinalIgnoreCase);
        var sources = new List<ConfiguredSource>();
        foreach (var (name, source) in settings.Sources.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (!source.Enabled)
            {
                continue;
            }

            var factory = source.Kind is not null && byKind.TryGetValue(source.Kind, out var match) ? match : null;
            sources.Add(new ConfiguredSource(
                name,
                source.Kind,
                factory,
                kind => new OfferSourceSettings(
                    name,
                    kind,
                    settings.UserAgent ?? string.Empty,
                    source.RateLimit,
                    source.Cadence,
                    source.Directory,
                    source.Address,
                    source.Filter,
                    source.Url,
                    source.Technology,
                    source.City,
                    source.Technologies,
                    source.Cities)));
        }

        return sources;
    }

    /// <summary>
    /// Snapshots enabled managed sources for one scheduled run without creating any adapters. Rows of a retired kind
    /// (<see cref="OfferSource.IsRetiredKind"/>) are left out.
    /// </summary>
    public async Task<IReadOnlyList<ConfiguredSource>> GetEnabledManagedSourcesAsync(OfferSourceStore store, CancellationToken cancellationToken)
    {
        var userAgent = options.Value.UserAgent ?? string.Empty;
        var byKind = factories.ToDictionary(f => f.Kind, StringComparer.OrdinalIgnoreCase);
        var sources = new List<ConfiguredSource>();
        var defaults = new OfferSourceOptions();
        foreach (var source in await store.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            // Retired kinds (#365) are never created or fetched, so they can't fail the Ingestion stage.
            if (!source.Enabled || OfferSource.IsRetiredKind(source.Kind))
            {
                continue;
            }

            var logName = "managed-" + (sources.Count + 1).ToString(CultureInfo.InvariantCulture);
            sources.Add(new ConfiguredSource(source.ArchiveKey, source.Kind, byKind.GetValueOrDefault(source.Kind),
                kind => new OfferSourceSettings(logName, kind, userAgent, defaults.RateLimit, defaults.Cadence,
                    Directory: null, Filter: source.Filter, Url: source.Url, Criteria: source.Criteria, ReadPlan: source.ReadPlan), logName));
        }

        return sources;
    }
}
