using System.Diagnostics;
using System.Xml;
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

    /// <summary>The internal cause of a refusal (<see cref="BoardSetupRefusalDetails"/>), for the log and span only.</summary>
    public string? RefusalDetail { get; init; }

    /// <summary>The pages the setup's analyzer opened (<see cref="BoardSetupResult.PagesOpened"/>); the test read's own are not added.</summary>
    public int PagesOpened { get; init; }

    /// <summary>The plans the setup tried on the board's listing (<see cref="BoardSetupResult.PlansTried"/>).</summary>
    public int PlansTried { get; init; }

    /// <summary>A refusal with <paramref name="code"/>.</summary>
    public static BoardSetupOutcome Refuse(string code) => new(code, [], null);

    /// <summary>A refusal with <paramref name="code"/> and its internal <paramref name="detail"/>.</summary>
    public static BoardSetupOutcome Refuse(string code, string detail) => new(code, [], null) { RefusalDetail = detail };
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
/// <remarks>
/// Each setup runs in a <see cref="SpanName"/> span with <see cref="BoardSetupAnalyzer.OutcomeTag"/> and, on a refusal,
/// <see cref="BoardSetupAnalyzer.RefusalReasonTag"/>; each refusal writes one Warning log line with the code, the
/// detail and the call count only.
/// </remarks>
public sealed partial class BoardSetupService(
    BoardSetupAnalyzer analyzer, BoardTestRead testRead, IOptions<IngestionOptions> options, LlmOptions llmOptions, ILogger<BoardSetupService>? logger = null)
    : IBoardSetupService
{
    /// <summary>The name of the span around the whole setup: the analyzer and the test read.</summary>
    public const string SpanName = "board-setup-run";

    /// <inheritdoc />
    public async Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, CancellationToken cancellationToken)
    {
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        var budget = BoardSetupBudget.Create(llmOptions);
        var outcome = await SetUpAsync(address, criteria, budget, cancellationToken).ConfigureAwait(false);
        outcome = outcome with { Calls = budget.Calls, SpentUsd = budget.SpentUsd };
        activity?.SetTag(BoardSetupAnalyzer.OutcomeTag, outcome.RefusalCode ?? "success");
        activity?.SetTag("jobradar.board_setup.calls", outcome.Calls);
        if (outcome.RefusalCode is { } code)
        {
            var detail = outcome.RefusalDetail ?? BoardSetupRefusalDetails.Unexpected;
            outcome = outcome with { RefusalDetail = detail };
            activity?.SetTag(BoardSetupAnalyzer.RefusalReasonTag, detail);
            activity?.SetStatus(ActivityStatusCode.Error, code);
            if (logger is not null)
            {
                LogRefusal(logger, code, detail, outcome.Calls);
            }
        }

        return outcome;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Board setup refused: {RefusalCode} ({RefusalDetail}) after {Calls} calls")]
    private static partial void LogRefusal(ILogger logger, string refusalCode, string refusalDetail, int calls);

    private async Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, BoardSetupBudget budget, CancellationToken cancellationToken)
    {
        var defaults = new OfferSourceOptions();
        var settings = new OfferSourceSettings(
            BoardSetupAnalyzer.FetcherName, Storage.OfferSource.BoardKind, options.Value.UserAgent ?? string.Empty, defaults.RateLimit, defaults.Cadence, null);

        // The test read of the latest plan the dry read accepted; null after a fetch or parse failure, with its detail.
        BoardTestReadResult? read = null;
        var offerPages = new OfferPageCache();
        var readFailure = BoardSetupRefusalDetails.Unexpected;

        // The test read of each plan sent back with detail_content_empty, by plan instance: the list-only fallback's own (#479).
        var keptReads = new Dictionary<ReadPlan, BoardTestReadResult>(ReferenceEqualityComparer.Instance);
        async Task<BoardPlanDiagnostic?> CheckAsync(ReadPlan plan, CancellationToken token)
        {
            read = null;
            try
            {
                read = await testRead.RunAsync(settings, plan, criteria, budget, offerPages, token).ConfigureAwait(false);
            }
            catch (SourceFetchFailedException)
            {
                readFailure = BoardSetupRefusalDetails.FetchFailed;
                return null;
            }
            catch (InvalidDataException)
            {
                readFailure = BoardSetupRefusalDetails.DataInvalid;
                return null;
            }
            catch (XmlException)
            {
                // A feed the test read can't parse (#450): a refusal, never an exception out of the setup.
                readFailure = BoardSetupRefusalDetails.FeedUnreadable;
                return null;
            }

            if (read is { Status: BoardTestReadStatus.Read, NotJobOffers: true })
            {
                return new BoardPlanDiagnostic(BoardPlanDiagnostics.NotJobOffers, Count: read.ExtractedSamples);
            }

            // Offer pages answered but the CSS detail content read no text on any (#476); `read` stays this plan's.
            if (read is { Status: BoardTestReadStatus.Read, OfferPages: OfferPagesStatus.NotWorking, DetailContentEmpty: { } empty })
            {
                keptReads[plan] = read;
                return empty;
            }

            return null;
        }

        var setup = await analyzer.AnalyzeAsync(address, criteria, budget, CheckAsync, cancellationToken).ConfigureAwait(false);
        if (setup.Plan is { } accepted && keptReads.TryGetValue(accepted, out var keptRead))
        {
            // The list-only fallback (#479): its own test read, never the shared one of a later plan.
            read = keptRead;
        }
        else if (setup.ListOnlyFallback is { Plan: { } fallback } kept && keptReads.TryGetValue(fallback, out keptRead)
            && read is null or { Status: BoardTestReadStatus.CostLimit or BoardTestReadStatus.NoOffers })
        {
            // A later plan whose test read failed, hit the budget or read nothing: back to the kept plan (#479).
            setup = kept with { PagesOpened = setup.PagesOpened, PlansTried = setup.PlansTried };
            read = keptRead;
        }

        var outcome = setup.Plan is null
            ? BoardSetupOutcome.Refuse(
                setup.RefusalCode ?? BoardSetupRefusals.SetupFailed, setup.RefusalDetail ?? BoardSetupRefusalDetails.Unexpected)
            : read is null
                ? BoardSetupOutcome.Refuse(BoardSetupPageCodes.TestReadFailed, readFailure)
                : read.Status switch
                {
                    BoardTestReadStatus.NoOffers => BoardSetupOutcome.Refuse(BoardSetupRefusals.NoOffers, BoardSetupRefusalDetails.NoOffers),
                    BoardTestReadStatus.CostLimit => BoardSetupOutcome.Refuse(BoardSetupBudget.CostLimitCode, BoardSetupRefusalDetails.CostLimit),
                    _ => new BoardSetupOutcome(null, setup.Warnings, read),
                };
        return outcome with { PagesOpened = setup.PagesOpened, PlansTried = setup.PlansTried };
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
