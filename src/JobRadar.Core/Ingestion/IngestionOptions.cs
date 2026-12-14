using Microsoft.Extensions.Options;

namespace JobRadar.Core.Ingestion;

/// <summary>Settings under <c>Ingestion</c>.</summary>
public sealed class IngestionOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Ingestion";

    /// <summary>The identifiable user agent every source uses; required.</summary>
    public string? UserAgent { get; set; }

    /// <summary>The shortest supported <see cref="Interval"/> (the worker's timer resolution).</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(1);

    /// <summary>The longest supported <see cref="Interval"/> (the worker's timer limit, about 49.7 days).</summary>
    public static readonly TimeSpan MaxInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>
    /// Time between ingestion runs of the worker, from <see cref="MinInterval"/> to <see cref="MaxInterval"/>.
    /// Defaults to 24 hours.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The longest source name the raw offer store accepts (<c>raw_offers.source</c>).</summary>
    public const int MaxSourceNameLength = 100;

    /// <summary>The configured sources, keyed by source name (stored as the raw offer's source).</summary>
    public Dictionary<string, OfferSourceOptions> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Settings under <c>Ingestion:Sources:&lt;name&gt;</c>.</summary>
public sealed class OfferSourceOptions
{
    /// <summary>Whether the job pulls from this source. Defaults to false.</summary>
    public bool Enabled { get; set; }

    /// <summary>The source implementation, e.g. <c>Fixture</c>; required when enabled.</summary>
    public string? Kind { get; set; }

    /// <summary>The most requests per minute the source may make; must be positive. Passed to the source.</summary>
    public int RateLimit { get; set; } = 10;

    /// <summary>How often the source wants to be read; must be positive. Passed to the source.</summary>
    public TimeSpan Cadence { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The directory a <c>Fixture</c> source reads; required for an enabled fixture source.</summary>
    public string? Directory { get; set; }
}

/// <summary>Rejects invalid ingestion settings at startup, naming the setting.</summary>
public sealed class IngestionOptionsValidator(IEnumerable<IOfferSourceFactory> factories) : IValidateOptions<IngestionOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, IngestionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var kinds = factories.Select(f => f.Kind).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failures = new List<string>();
        const string section = IngestionOptions.SectionName;
        if (string.IsNullOrWhiteSpace(options.UserAgent))
        {
            failures.Add($"{section}:{nameof(IngestionOptions.UserAgent)} must be set to a non-empty user agent.");
        }

        if (options.Interval < IngestionOptions.MinInterval || options.Interval > IngestionOptions.MaxInterval)
        {
            failures.Add($"{section}:{nameof(IngestionOptions.Interval)} must be a time span from {IngestionOptions.MinInterval} to {IngestionOptions.MaxInterval}.");
        }

        foreach (var (sourceName, source) in options.Sources)
        {
            var prefix = $"{section}:{nameof(IngestionOptions.Sources)}:{sourceName}";
            if (source.RateLimit <= 0)
            {
                failures.Add($"{prefix}:{nameof(OfferSourceOptions.RateLimit)} must be a positive number of requests per minute.");
            }

            if (source.Cadence <= TimeSpan.Zero)
            {
                failures.Add($"{prefix}:{nameof(OfferSourceOptions.Cadence)} must be a positive time span.");
            }

            if (!source.Enabled)
            {
                continue;
            }

            if (sourceName.Length > IngestionOptions.MaxSourceNameLength)
            {
                failures.Add($"{prefix} has a source name longer than {IngestionOptions.MaxSourceNameLength} characters, the longest the raw offer store accepts.");
            }

            if (string.IsNullOrWhiteSpace(source.Kind) || !kinds.Contains(source.Kind))
            {
                failures.Add($"{prefix}:{nameof(OfferSourceOptions.Kind)} must name a known source kind ({string.Join(", ", kinds.Order(StringComparer.Ordinal))}).");
            }
            else if (string.Equals(source.Kind, FixtureOfferSource.KindName, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(source.Directory))
            {
                failures.Add($"{prefix}:{nameof(OfferSourceOptions.Directory)} must be set for an enabled fixture source.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
