using System.Text.Json;
using JobRadar.Core.Criteria;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Logging;

namespace JobRadar.Core.Ingestion;

/// <summary>Whether a test read found offers.</summary>
public enum BoardTestReadStatus
{
    /// <summary>The read without options returned offers; the options were tested.</summary>
    Read,

    /// <summary>The read without options returned no offers; nothing was tested or judged.</summary>
    NoOffers,

    /// <summary>
    /// The setup's <see cref="BoardSetupBudget"/> refused the next judge call: the read stopped with
    /// <see cref="BoardSetupBudget.CostLimitCode"/>, with no verified plan and no samples.
    /// </summary>
    CostLimit,
}

/// <summary>One sample offer of a test read: its title (if any) and URL.</summary>
public sealed record BoardTestSample(string? Title, string Url);

/// <summary>A search option the test read dropped, with a fixed reason code (never content).</summary>
public sealed record DroppedSearchOption(PlanSearchOption Option, string Reason);

/// <summary>
/// The outcome of <see cref="BoardTestRead.RunAsync"/>: the verified plan (the candidate with only the kept options),
/// up to <see cref="BoardTestRead.MaxSamples"/> sample offers, the criterion ids the board applies and those judged after
/// reading, the dropped options and the judge cost spent in USD. On <see cref="BoardTestReadStatus.CostLimit"/>
/// <see cref="VerifiedPlan"/> is null and <see cref="StopCode"/> is <see cref="BoardSetupBudget.CostLimitCode"/>.
/// </summary>
public sealed record BoardTestReadResult(
    BoardTestReadStatus Status,
    ReadPlan? VerifiedPlan,
    IReadOnlyList<BoardTestSample> Samples,
    IReadOnlyList<string> AppliedCriteria,
    IReadOnlyList<string> JudgedAfterReading,
    IReadOnlyList<DroppedSearchOption> DroppedOptions,
    decimal CostSpent)
{
    /// <summary>The fixed code the read stopped with, or null when it ran to the end.</summary>
    public string? StopCode => Status == BoardTestReadStatus.CostLimit ? BoardSetupBudget.CostLimitCode : null;
}

/// <summary>
/// Test-reads a candidate <see cref="ReadPlan"/>: once without search options and once with each option alone, at most
/// <see cref="PageCap"/> listing pages per read, through <see cref="GenericBoardOfferSource"/>. An option is kept only
/// when its read returns fewer offers, every checked offer of it meets its criterion (per <see cref="ICriteriaJudge"/>)
/// and every matching offer of the read without options is still in it. Checks run in this order and the first that
/// applies gives the reason: <see cref="NoOffersReason"/>, <see cref="NotNarrowingReason"/>,
/// <see cref="FailsCriterionReason"/>, <see cref="UndeterminedReason"/>, <see cref="HidesMatchReason"/>.
/// </summary>
public sealed class BoardTestRead
{
    /// <summary>The most listing pages one read fetches.</summary>
    public const int PageCap = 2;

    /// <summary>The most sample offers in the result, and the most new offers of one option read judged on their own.</summary>
    public const int MaxSamples = 5;

    /// <summary>The option's read returned no offers.</summary>
    public const string NoOffersReason = "no_offers";

    /// <summary>The option's read returned as many offers or more (the board ignores it).</summary>
    public const string NotNarrowingReason = "not_narrowing";

    /// <summary>An offer of the option's read does not meet its criterion.</summary>
    public const string FailsCriterionReason = "fails_criterion";

    /// <summary>The option's read leaves out a matching offer of the read without options.</summary>
    public const string HidesMatchReason = "hides_match";

    /// <summary>The pages read can't show whether the option narrows as meant.</summary>
    public const string UndeterminedReason = "undetermined";

    private readonly ICriteriaJudge _judge;
    private readonly Func<OfferSourceSettings, IPublicSourceFetcher> _createFetcher;

    /// <summary>Creates the test read; every listing request goes through a <see cref="PublicSourceFetcher"/> per read.</summary>
    public BoardTestRead(ICriteriaJudge judge, TelemetryHostResolver resolver, TimeProvider time, ILogger<PublicSourceFetcher>? logger = null, ISourceConnector? connector = null)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(time);
        _judge = judge ?? throw new ArgumentNullException(nameof(judge));
        _createFetcher = settings => new PublicSourceFetcher(settings, resolver, time, logger, connector);
    }

    private enum Match
    {
        Meets,
        NotMeets,
        Unknown,
    }

    /// <summary>The name of the test read's span.</summary>
    public const string SpanName = "board-test-read";

    /// <summary>
    /// Runs the test read of <paramref name="plan"/> against <paramref name="criteria"/>, asking
    /// <paramref name="budget"/> (the setup's, shared with <see cref="BoardSetupAnalyzer"/>) before each judge call. At
    /// its cap the read stops with <see cref="BoardTestReadStatus.CostLimit"/>. Its span carries the outcome code and
    /// counts only.
    /// </summary>
    public async Task<BoardTestReadResult> RunAsync(
        OfferSourceSettings settings, ReadPlan plan, SourceCriteria criteria, BoardSetupBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(criteria);
        ArgumentNullException.ThrowIfNull(budget);
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        var cost = new CostCounter(budget);
        BoardTestReadResult result;
        try
        {
            result = await RunCoreAsync(settings, plan, criteria, cost, cancellationToken).ConfigureAwait(false);
        }
        catch (CostLimitReachedException)
        {
            result = new BoardTestReadResult(BoardTestReadStatus.CostLimit, null, [], [], [], [], cost.Total);
        }

        activity?.SetTag("jobradar.board_test_read.outcome", result.StopCode ?? result.Status.ToString());
        activity?.SetTag("jobradar.board_test_read.calls", budget.Calls);
        activity?.SetTag("jobradar.board_test_read.usd", (double)budget.RoundedSpentUsd);
        if (result.StopCode is { } code)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, code);
        }

        return result;
    }

    private async Task<BoardTestReadResult> RunCoreAsync(
        OfferSourceSettings settings, ReadPlan plan, SourceCriteria criteria, CostCounter cost, CancellationToken cancellationToken)
    {

        var baseRead = await ReadAsync(settings, WithOptions(plan, [], PageCap), cancellationToken).ConfigureAwait(false);
        var allIds = criteria.Criteria.Select(c => c.Id).ToList();
        if (baseRead.Offers.Count == 0)
        {
            return new BoardTestReadResult(
                BoardTestReadStatus.NoOffers, WithOptions(plan, [], plan.Paging.MaxPages), [], [], allIds,
                plan.SearchOptions.Select(o => new DroppedSearchOption(o, NoOffersReason)).ToList(), 0m);
        }

        var optionCriteria = new SourceCriteria(criteria.Criteria
            .Where(c => plan.SearchOptions.Any(o => o.CriterionId == c.Id)));
        var baseVerdicts = new Dictionary<string, IReadOnlyDictionary<string, Match>>(StringComparer.Ordinal);
        if (optionCriteria.Criteria.Count > 0)
        {
            foreach (var offer in baseRead.Offers)
            {
                baseVerdicts[offer.ExternalId] = await JudgeAsync(offer, optionCriteria, cost, cancellationToken).ConfigureAwait(false);
            }
        }

        var kept = new List<(PlanSearchOption Option, ReadResult Read)>();
        var dropped = new List<DroppedSearchOption>();
        foreach (var option in plan.SearchOptions)
        {
            var criterion = criteria.Criteria.FirstOrDefault(c => c.Id == option.CriterionId);
            if (criterion is null)
            {
                dropped.Add(new DroppedSearchOption(option, UndeterminedReason));
                continue;
            }

            ReadResult optionRead;
            try
            {
                optionRead = await ReadAsync(settings, WithOptions(plan, [option], PageCap), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SourceFetchFailedException or InvalidDataException)
            {
                dropped.Add(new DroppedSearchOption(option, UndeterminedReason));
                continue;
            }

            var reason = await DecideAsync(criterion, baseRead, baseVerdicts, optionRead, cost, cancellationToken).ConfigureAwait(false);
            if (reason is null)
            {
                kept.Add((option, optionRead));
            }
            else
            {
                dropped.Add(new DroppedSearchOption(option, reason));
            }
        }

        var applied = allIds.Where(id => kept.Any(k => k.Option.CriterionId == id)).ToList();
        var judgedAfter = allIds.Where(id => !applied.Contains(id, StringComparer.Ordinal)).ToList();
        var verified = WithOptions(plan, kept.Select(k => k.Option).ToList(), plan.Paging.MaxPages);
        return new BoardTestReadResult(
            BoardTestReadStatus.Read, verified, Samples(baseRead, kept.Select(k => k.Read).ToList()), applied, judgedAfter, dropped, cost.Total);
    }

    private async Task<string?> DecideAsync(
        SourceCriterion criterion,
        ReadResult baseRead,
        Dictionary<string, IReadOnlyDictionary<string, Match>> baseVerdicts,
        ReadResult optionRead,
        CostCounter cost,
        CancellationToken cancellationToken)
    {
        if (optionRead.Offers.Count == 0)
        {
            return NoOffersReason;
        }

        if (optionRead.Offers.Count >= baseRead.Offers.Count)
        {
            return NotNarrowingReason;
        }

        var single = new SourceCriteria([criterion]);
        var checkedMatches = new List<Match>();
        var newJudged = 0;
        foreach (var offer in optionRead.Offers)
        {
            if (baseVerdicts.TryGetValue(offer.ExternalId, out var known))
            {
                checkedMatches.Add(MatchOf(known, criterion.Id));
            }
            else if (newJudged < MaxSamples)
            {
                newJudged++;
                checkedMatches.Add(MatchOf(await JudgeAsync(offer, single, cost, cancellationToken).ConfigureAwait(false), criterion.Id));
            }
        }

        if (checkedMatches.Contains(Match.NotMeets))
        {
            return FailsCriterionReason;
        }

        var baseMatches = baseRead.Offers.Select(o => (o.ExternalId, Match: MatchOf(baseVerdicts[o.ExternalId], criterion.Id))).ToList();
        if (checkedMatches.Contains(Match.Unknown)
            || baseMatches.Any(m => m.Match == Match.Unknown)
            || !baseMatches.Any(m => m.Match == Match.Meets))
        {
            return UndeterminedReason;
        }

        var optionIds = optionRead.Offers.Select(o => o.ExternalId).ToHashSet(StringComparer.Ordinal);
        if (baseMatches.Any(m => m.Match == Match.Meets && !optionIds.Contains(m.ExternalId)))
        {
            return optionRead.FilledCap ? UndeterminedReason : HidesMatchReason;
        }

        return null;
    }

    /// <summary>
    /// The one place every judge call goes through: the budget is asked first, and the call's reported cost is added to
    /// the run's total and to the budget.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, Match>> JudgeAsync(SourceOffer offer, SourceCriteria criteria, CostCounter cost, CancellationToken cancellationToken)
    {
        if (!cost.Budget.TryStartCall())
        {
            throw new CostLimitReachedException();
        }

        var judgment = await _judge.JudgeAsync(offer.Payload, criteria, cancellationToken).ConfigureAwait(false);
        cost.Total += judgment.Cost;
        cost.Budget.Record(judgment.Cost);
        if (!judgment.Succeeded)
        {
            return new Dictionary<string, Match>(StringComparer.Ordinal);
        }

        var matches = new Dictionary<string, Match>(StringComparer.Ordinal);
        foreach (var verdict in judgment.Verdicts)
        {
            matches[verdict.CriterionId] = verdict is { Status: CriterionVerdictStatus.Answered, Answer: CriterionAnswer.Meets }
                ? Match.Meets
                : Match.NotMeets;
        }

        return matches;
    }

    private static Match MatchOf(IReadOnlyDictionary<string, Match> matches, string criterionId) =>
        matches.TryGetValue(criterionId, out var match) ? match : Match.Unknown;

    /// <summary>Samples from the offers every kept option's read returned, or from the read without options when none is kept.</summary>
    private static List<BoardTestSample> Samples(ReadResult baseRead, IReadOnlyList<ReadResult> keptReads)
    {
        IEnumerable<SourceOffer> offers = keptReads.Count == 0 ? baseRead.Offers : keptReads[0].Offers;
        foreach (var other in keptReads.Skip(1))
        {
            var ids = other.Offers.Select(o => o.ExternalId).ToHashSet(StringComparer.Ordinal);
            offers = offers.Where(o => ids.Contains(o.ExternalId));
        }

        return offers.Select(Sample).OfType<BoardTestSample>().Take(MaxSamples).ToList();
    }

    private static BoardTestSample? Sample(SourceOffer offer)
    {
        try
        {
            using var payload = JsonDocument.Parse(offer.Payload);
            var root = payload.RootElement;
            var url = root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            var title = root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            return url is null ? null : new BoardTestSample(title, url);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ReadPlan WithOptions(ReadPlan plan, IReadOnlyList<PlanSearchOption> options, int maxPages) => new(
        plan.Method,
        plan.BoardHost,
        plan.ListingUrlTemplate,
        new ReadPaging(plan.Paging.Start, plan.Paging.Step, Math.Min(plan.Paging.MaxPages, maxPages)),
        plan.Items,
        options,
        plan.Detail,
        plan.Listing);

    private async Task<ReadResult> ReadAsync(OfferSourceSettings settings, ReadPlan plan, CancellationToken cancellationToken)
    {
        CountingFetcher? counter = null;
        var source = new GenericBoardOfferSource(settings, plan, s => counter = new CountingFetcher(_createFetcher(s)));
        var offers = new List<SourceOffer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var itemsOnLastAllowedPage = false;
        var hasMorePages = plan.ListingUrlTemplate.Contains(ReadPlan.PageToken, StringComparison.Ordinal)
            || plan.Listing?.NextPageSelector is not null;
        await foreach (var item in source.FetchAsync(cancellationToken).ConfigureAwait(false))
        {
            if (hasMorePages && counter?.Pages == plan.Paging.MaxPages)
            {
                itemsOnLastAllowedPage = true;
            }

            if (item.Offer is { } offer && seen.Add(offer.ExternalId))
            {
                offers.Add(offer);
            }
        }

        return new ReadResult(offers, itemsOnLastAllowedPage);
    }

    /// <summary>The distinct offers of one read, and whether its last allowed page still had entries (more may follow).</summary>
    private sealed record ReadResult(IReadOnlyList<SourceOffer> Offers, bool FilledCap);

    private sealed class CostCounter(BoardSetupBudget budget)
    {
        public BoardSetupBudget Budget { get; } = budget;

        public decimal Total { get; set; }
    }

    private sealed class CostLimitReachedException : Exception
    {
    }

    private sealed class CountingFetcher(IPublicSourceFetcher inner) : IPublicSourceFetcher
    {
        public int Pages { get; private set; }

        public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
        {
            Pages++;
            return inner.FetchAsync(uri, cancellationToken);
        }

        public void Dispose() => inner.Dispose();
    }
}
