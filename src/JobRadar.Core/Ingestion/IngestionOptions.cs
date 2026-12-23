using JobRadar.Core.Storage;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Ingestion;

/// <summary>Settings under <c>Ingestion</c>.</summary>
public sealed class IngestionOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Ingestion";

    /// <summary>The identifiable user agent every source uses; required.</summary>
    public string? UserAgent { get; set; }

    /// <summary>The longest source name the raw offer store accepts (<c>raw_offers.source</c>).</summary>
    public const int MaxSourceNameLength = 100;

    /// <summary>The configured sources, keyed by source name (stored as the raw offer's source).</summary>
    public Dictionary<string, OfferSourceOptions> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The offer pages the daily run opens (<c>Ingestion:OfferPages</c>).</summary>
    public OfferPagesOptions OfferPages { get; } = new();

    /// <summary>The limits of every source fetch (<c>Ingestion:Fetch</c>).</summary>
    public FetchOptions Fetch { get; } = new();
}

/// <summary>Settings under <c>Ingestion:Fetch</c>.</summary>
public sealed class FetchOptions
{
    /// <summary>The full name of <see cref="MaxResponseBytes"/>.</summary>
    public const string MaxResponseBytesSetting = IngestionOptions.SectionName + ":" + nameof(IngestionOptions.Fetch) + ":" + nameof(MaxResponseBytes);

    /// <summary>The most body bytes one fetched response may have; must be positive. Defaults to 32 MiB.</summary>
    public long MaxResponseBytes { get; set; } = SourceFetchLimits.DefaultMaxResponseBytes;
}

/// <summary>Settings under <c>Ingestion:OfferPages</c>.</summary>
public sealed class OfferPagesOptions
{
    /// <summary>The full name of <see cref="MaxPerRun"/>.</summary>
    public const string MaxPerRunSetting = IngestionOptions.SectionName + ":" + nameof(IngestionOptions.OfferPages) + ":" + nameof(MaxPerRun);

    /// <summary>The largest allowed <see cref="MaxPerRun"/>.</summary>
    public const int MaxPerRunLimit = 1000;

    /// <summary>
    /// The most offer pages one run opens over all Board sources with a detail part, 0 to 1000 (0 opens none).
    /// Defaults to 100: about 10 minutes at the default pacing of 10 requests per minute.
    /// </summary>
    public int MaxPerRun { get; set; } = 100;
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

    /// <summary>Optional: the address a reader fetches (e.g. a feed URL), passed to the source verbatim.</summary>
    public string? Address { get; set; }

    /// <summary>Optional: the filter a reader applies, passed to the source verbatim.</summary>
    public string? Filter { get; set; }

    /// <summary>The absolute HTTP(S) feed URL; required for an enabled <c>Rss</c> source.</summary>
    public string? Url { get; set; }

    /// <summary>Optional No Fluff Jobs technology slug.</summary>
    public string? Technology { get; set; }

    /// <summary>Optional No Fluff Jobs city slug.</summary>
    public string? City { get; set; }

    /// <summary>Optional comma-separated category slugs for a <c>JustJoinIt</c> source.</summary>
    public string? Technologies { get; set; }

    /// <summary>Optional comma-separated city names for a <c>JustJoinIt</c> source.</summary>
    public string? Cities { get; set; }
}

/// <summary>
/// Rejects invalid ingestion settings, naming the setting. The manual command allows only Fixture; the worker
/// also allows Rss, NoFluffJobs and JustJoinIt. A disabled source may omit Kind, and no name may use <see cref="OfferSource.ArchiveKeyPrefix"/>.
/// </summary>
public sealed class IngestionOptionsValidator(bool fixtureOnly = false) : IValidateOptions<IngestionOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, IngestionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        const string section = IngestionOptions.SectionName;
        if (string.IsNullOrWhiteSpace(options.UserAgent))
        {
            failures.Add($"{section}:{nameof(IngestionOptions.UserAgent)} must be set to a non-empty user agent.");
        }

        if (options.OfferPages.MaxPerRun is < 0 or > OfferPagesOptions.MaxPerRunLimit)
        {
            failures.Add($"{OfferPagesOptions.MaxPerRunSetting} must be between 0 and {OfferPagesOptions.MaxPerRunLimit} offer pages per run.");
        }

        if (options.Fetch.MaxResponseBytes <= 0)
        {
            failures.Add($"{FetchOptions.MaxResponseBytesSetting} must be a positive number of bytes.");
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

            if (sourceName.StartsWith(OfferSource.ArchiveKeyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"{prefix} starts with '{OfferSource.ArchiveKeyPrefix}', the reserved prefix of managed archive keys; configured source names may not use it.");
            }

            var isFixture = string.Equals(source.Kind, FixtureOfferSource.KindName, StringComparison.OrdinalIgnoreCase);
            var isRss = !fixtureOnly && string.Equals(source.Kind, RssOfferSource.KindName, StringComparison.OrdinalIgnoreCase);
            var isNoFluffJobs = !fixtureOnly && string.Equals(source.Kind, NoFluffJobsOfferSource.KindName, StringComparison.OrdinalIgnoreCase);
            var isJustJoinIt = !fixtureOnly && string.Equals(source.Kind, JustJoinItOfferSource.KindName, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(source.Kind) && !isFixture && !isRss && !isNoFluffJobs && !isJustJoinIt)
            {
                var allowed = fixtureOnly
                    ? $"'{FixtureOfferSource.KindName}'"
                    : $"'{FixtureOfferSource.KindName}', '{RssOfferSource.KindName}', '{NoFluffJobsOfferSource.KindName}' or '{JustJoinItOfferSource.KindName}'";
                failures.Add($"{prefix}:{nameof(OfferSourceOptions.Kind)} must be {allowed}, even while disabled.");
            }

            if (!source.Enabled)
            {
                continue;
            }

            if (sourceName.Length > IngestionOptions.MaxSourceNameLength)
            {
                failures.Add($"{prefix} has a source name longer than {IngestionOptions.MaxSourceNameLength} characters, the longest the raw offer store accepts.");
            }

            if (string.IsNullOrWhiteSpace(source.Kind))
            {
                failures.Add($"{prefix}:{nameof(OfferSourceOptions.Kind)} must be set for an enabled source.");
            }
            else if (isFixture && string.IsNullOrWhiteSpace(source.Directory))
            {
                failures.Add($"{prefix}:{nameof(OfferSourceOptions.Directory)} must be set for an enabled fixture source.");
            }
            else if (isRss && RssOfferSource.ParseFeedUrl(source.Url) is null)
            {
                failures.Add($"{prefix}:{nameof(OfferSourceOptions.Url)} must be an absolute HTTP(S) URL for an enabled RSS source.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
