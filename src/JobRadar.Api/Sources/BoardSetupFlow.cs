using System.Security.Cryptography;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Api.Sources;

/// <summary>A board setup shown as a preview and waiting for the owner's confirm; the form carries only its id.</summary>
public sealed record PendingBoardSetup(
    long? SourceId,
    string Address,
    string Filter,
    SourceCriteria Criteria,
    ReadPlan Plan,
    IReadOnlyList<BoardTestSample> Samples,
    IReadOnlyList<string> Applied,
    IReadOnlyList<string> JudgedAfterReading,
    IReadOnlyList<BoardSetupWarning> Warnings)
{
    /// <summary>The test read's field checks of the first samples, in sample order (#272).</summary>
    public IReadOnlyList<BoardFieldCheck> FieldChecks { get; init; } = [];

    /// <summary>Whether the plan's offer-page part worked in the test read.</summary>
    public OfferPagesStatus OfferPages { get; init; } = OfferPagesStatus.NotUsed;

    /// <summary>The saved filter the board was set up with; null for a new filter or none.</summary>
    public long? FilterId { get; init; }

    /// <summary>The name a new filter (<see cref="Filter"/>) is saved under on confirm; null for a saved filter or none.</summary>
    public string? NewFilterName { get; init; }
}

/// <summary>
/// Pending board setups in this process's memory, under random ids, for <see cref="Lifetime"/>. A restart loses them;
/// the owner sets the board up again.
/// </summary>
public sealed class PendingBoardSetups(IMemoryCache cache)
{
    /// <summary>How long a pending setup is kept.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private const string Prefix = "pending-board-setup:";

    /// <summary>Stores <paramref name="setup"/> and returns its new id.</summary>
    public string Add(PendingBoardSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        cache.Set(Prefix + id, setup, Lifetime);
        return id;
    }

    /// <summary>The pending setup with <paramref name="id"/>, or null; it stays pending.</summary>
    public PendingBoardSetup? Find(string? id) =>
        !string.IsNullOrEmpty(id) && cache.TryGetValue(Prefix + id, out PendingBoardSetup? setup) ? setup : null;

    /// <summary>Drops the pending setup with <paramref name="id"/>.</summary>
    public void Remove(string id) => cache.Remove(Prefix + id);
}

/// <summary>Registers the /sources board setup (#266).</summary>
public static class BoardSetupFlowServiceCollectionExtensions
{
    /// <summary>The app's user agent when <c>Ingestion:UserAgent</c> is not set for the API.</summary>
    public const string DefaultUserAgent = "JobRadar/0.1 (+https://github.com/DanielDziubecki/job-radar)";

    /// <summary>
    /// Adds the analyzer, the test read, <see cref="IBoardSetupService"/> and the pending store. Needs AddJobRadarLlm and
    /// AddJobRadarPrompts (the market questions add both) and the telemetry registration.
    /// </summary>
    public static IServiceCollection AddBoardSetupFlow(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddMemoryCache();
        services.AddOptions<IngestionOptions>()
            .Bind(configuration.GetSection(IngestionOptions.SectionName))
            .PostConfigure(options => options.UserAgent = string.IsNullOrWhiteSpace(options.UserAgent) ? DefaultUserAgent : options.UserAgent);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<TelemetryHostResolver>();
        services.TryAddSingleton<PublicSourceFetcherFactory>();
        services.AddJobRadarBoardSetupService();
        services.TryAddSingleton<PendingBoardSetups>();
        services.TryAddSingleton<BoardBatches>();
        services.AddHostedService<BoardBatchWorker>();
        return services;
    }
}
