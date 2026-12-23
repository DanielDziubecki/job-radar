using System.Security.Cryptography;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Sources;

/// <summary>
/// The outcome of a board setup on /sources: a refusal with a fixed code (<see cref="RefusalCode"/>), or the setup's
/// warnings and the test read of its plan.
/// </summary>
public sealed record BoardSetupOutcome(string? RefusalCode, IReadOnlyList<BoardSetupWarning> Warnings, BoardTestReadResult? TestRead)
{
    /// <summary>A refusal with <paramref name="code"/>.</summary>
    public static BoardSetupOutcome Refuse(string code) => new(code, [], null);
}

/// <summary>The fixed refusal codes /sources adds to <see cref="BoardSetupRefusals"/>.</summary>
public static class BoardSetupPageCodes
{
    /// <summary>The test read of the plan failed to fetch or parse the board.</summary>
    public const string TestReadFailed = "test_read_failed";

    /// <summary>The pending setup is unknown, expired or made for another source.</summary>
    public const string SetupExpired = "setup_expired";
}

/// <summary>Sets a job board up from its address (<see cref="BoardSetupAnalyzer"/>) and test-reads the plan (<see cref="BoardTestRead"/>).</summary>
public interface IBoardSetupService
{
    /// <summary>Works out a plan for the board at <paramref name="address"/> and test-reads it against <paramref name="criteria"/>.</summary>
    Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, CancellationToken cancellationToken);
}

/// <summary>
/// The real setup: the model-backed analyzer, then the test read over the public fetcher. Each call gets its own fresh
/// <see cref="BoardSetupBudget"/> from <c>Llm:Limits:BoardSetup</c>, shared by the analyzer and the test read.
/// </summary>
public sealed class BoardSetupService(BoardSetupAnalyzer analyzer, BoardTestRead testRead, IOptions<IngestionOptions> options, LlmOptions llmOptions) : IBoardSetupService
{
    /// <inheritdoc />
    public async Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, CancellationToken cancellationToken)
    {
        var budget = BoardSetupBudget.Create(llmOptions);
        var setup = await analyzer.AnalyzeAsync(address, criteria, budget, cancellationToken).ConfigureAwait(false);
        if (setup.Plan is not { } plan)
        {
            return BoardSetupOutcome.Refuse(setup.RefusalCode ?? BoardSetupRefusals.SetupFailed);
        }

        var defaults = new OfferSourceOptions();
        var settings = new OfferSourceSettings(
            BoardSetupAnalyzer.FetcherName, Core.Storage.OfferSource.BoardKind, options.Value.UserAgent ?? string.Empty, defaults.RateLimit, defaults.Cadence, null);
        BoardTestReadResult read;
        try
        {
            read = await testRead.RunAsync(settings, plan, criteria, budget, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SourceFetchFailedException or InvalidDataException)
        {
            return BoardSetupOutcome.Refuse(BoardSetupPageCodes.TestReadFailed);
        }

        return read.Status switch
        {
            BoardTestReadStatus.NoOffers => BoardSetupOutcome.Refuse(BoardSetupRefusals.NoOffers),
            BoardTestReadStatus.CostLimit => BoardSetupOutcome.Refuse(BoardSetupBudget.CostLimitCode),
            _ => new BoardSetupOutcome(null, setup.Warnings, read),
        };
    }
}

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
        services.AddJobRadarBoardSetup();
        services.TryAddSingleton(provider => new BoardTestRead(
            provider.GetRequiredService<Core.Criteria.ICriteriaJudge>(),
            provider.GetRequiredKeyedService<Microsoft.Extensions.AI.IChatClient>(LlmSteps.Extraction),
            provider.GetRequiredService<IPromptProvider>(),
            provider.GetRequiredService<TelemetryHostResolver>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<PublicSourceFetcher>>(),
            provider.GetService<ISourceConnector>()));
        services.TryAddSingleton<IBoardSetupService, BoardSetupService>();
        services.TryAddSingleton<PendingBoardSetups>();
        services.TryAddSingleton<BoardBatches>();
        services.AddHostedService<BoardBatchWorker>();
        return services;
    }
}
