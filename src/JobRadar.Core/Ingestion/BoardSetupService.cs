using JobRadar.Core.Llm;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// The outcome of a board setup: a refusal with a fixed code (<see cref="RefusalCode"/>), or the setup's warnings and the
/// test read of its plan. <see cref="Calls"/> and <see cref="SpentUsd"/> are the setup's own budget at its end.
/// </summary>
public sealed record BoardSetupOutcome(string? RefusalCode, IReadOnlyList<BoardSetupWarning> Warnings, BoardTestReadResult? TestRead)
{
    /// <summary>The model calls this setup made (analyzer and test read).</summary>
    public int Calls { get; init; }

    /// <summary>The reported USD this setup spent.</summary>
    public decimal SpentUsd { get; init; }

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

/// <summary>
/// Sets a job board up from its address (<see cref="BoardSetupAnalyzer"/>) and test-reads the plan (<see cref="BoardTestRead"/>);
/// a plan whose test read finds no job offers goes back to the model as a correction.
/// </summary>
public interface IBoardSetupService
{
    /// <summary>Works out a plan for the board at <paramref name="address"/> and test-reads it against <paramref name="criteria"/>.</summary>
    Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, CancellationToken cancellationToken);
}

/// <summary>
/// The real setup: the model-backed analyzer, then the test read over the public fetcher. Each call gets its own fresh
/// <see cref="BoardSetupBudget"/> from <c>Llm:Limits:BoardSetup</c>, shared by the analyzer and the test read; its calls
/// and spend are returned on the outcome.
/// </summary>
public sealed class BoardSetupService(BoardSetupAnalyzer analyzer, BoardTestRead testRead, IOptions<IngestionOptions> options, LlmOptions llmOptions) : IBoardSetupService
{
    /// <inheritdoc />
    public async Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, CancellationToken cancellationToken)
    {
        var budget = BoardSetupBudget.Create(llmOptions);
        var outcome = await SetUpAsync(address, criteria, budget, cancellationToken).ConfigureAwait(false);
        return outcome with { Calls = budget.Calls, SpentUsd = budget.SpentUsd };
    }

    private async Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, BoardSetupBudget budget, CancellationToken cancellationToken)
    {
        var defaults = new OfferSourceOptions();
        var settings = new OfferSourceSettings(
            BoardSetupAnalyzer.FetcherName, Storage.OfferSource.BoardKind, options.Value.UserAgent ?? string.Empty, defaults.RateLimit, defaults.Cadence, null);

        // The test read of the latest plan the dry read accepted; null after a fetch or parse failure.
        BoardTestReadResult? read = null;
        async Task<BoardPlanDiagnostic?> CheckAsync(ReadPlan plan, CancellationToken token)
        {
            try
            {
                read = await testRead.RunAsync(settings, plan, criteria, budget, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SourceFetchFailedException or InvalidDataException)
            {
                read = null;
                return null;
            }

            return read is { Status: BoardTestReadStatus.Read, NotJobOffers: true }
                ? new BoardPlanDiagnostic(BoardPlanDiagnostics.NotJobOffers, Count: read.ExtractedSamples)
                : null;
        }

        var setup = await analyzer.AnalyzeAsync(address, criteria, budget, CheckAsync, cancellationToken).ConfigureAwait(false);
        if (setup.Plan is null)
        {
            return BoardSetupOutcome.Refuse(setup.RefusalCode ?? BoardSetupRefusals.SetupFailed);
        }

        if (read is null)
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

/// <summary>Registers the whole board setup: analyzer, test read and <see cref="IBoardSetupService"/>.</summary>
public static class BoardSetupServiceServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="BoardSetupAnalyzer"/>, <see cref="BoardTestRead"/> and <see cref="BoardSetupService"/>. Needs
    /// AddJobRadarLlm, AddJobRadarPrompts, <see cref="IngestionOptions"/>, <see cref="TimeProvider"/>,
    /// <see cref="TelemetryHostResolver"/> and <see cref="PublicSourceFetcherFactory"/>.
    /// </summary>
    public static IServiceCollection AddJobRadarBoardSetupService(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddJobRadarBoardSetup();
        services.TryAddSingleton(provider => new BoardTestRead(
            provider.GetRequiredService<Criteria.ICriteriaJudge>(),
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.Extraction),
            provider.GetRequiredService<IPromptProvider>(),
            provider.GetRequiredService<TelemetryHostResolver>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<PublicSourceFetcher>>(),
            provider.GetService<ISourceConnector>()));
        services.TryAddSingleton<IBoardSetupService, BoardSetupService>();
        return services;
    }
}
