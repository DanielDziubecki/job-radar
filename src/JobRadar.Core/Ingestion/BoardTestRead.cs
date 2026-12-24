using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Criteria;
using JobRadar.Core.Extraction;
using JobRadar.Core.Llm;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;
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

/// <summary>Whether the plan's offer-page part (<see cref="DetailPart"/>) worked in the test read's field check.</summary>
public enum OfferPagesStatus
{
    /// <summary>The plan has no detail part: fields are checked on the listing content.</summary>
    NotUsed,

    /// <summary>At least one sample offer page was read.</summary>
    Working,

    /// <summary>The plan has a detail part, samples were tried and no page was read.</summary>
    NotWorking,
}

/// <summary>Whether a field was found in a sample offer by the extraction step.</summary>
public enum FieldMark
{
    /// <summary>The extraction answer holds the field.</summary>
    Found,

    /// <summary>The extraction answer was valid but has no value for the field.</summary>
    NotFound,

    /// <summary>No valid extraction answer: the page wasn't read, the call wasn't made or failed.</summary>
    NotChecked,
}

/// <summary>
/// The field check of one sample offer (the sample at the same index in <see cref="BoardTestReadResult.Samples"/>):
/// whether it came from the offer's page, the page's fixed reason code when the page wasn't read, the fixed reason the
/// fields weren't checked (null when they were, or when <see cref="PageReason"/> says why) and the three marks.
/// </summary>
public sealed record BoardFieldCheck(bool FromPage, string? PageReason, string? NotCheckedReason, FieldMark Pay, FieldMark ContractType, FieldMark Requirements)
{
    /// <summary>A check whose fields weren't checked, with the page's reason code or the not-checked reason.</summary>
    public static BoardFieldCheck NotChecked(bool fromPage, string? pageReason, string? reason) =>
        new(fromPage, pageReason, reason, FieldMark.NotChecked, FieldMark.NotChecked, FieldMark.NotChecked);
}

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
    /// <summary>The field checks of the first <see cref="BoardTestRead.OfferPageCap"/> samples, in sample order.</summary>
    public IReadOnlyList<BoardFieldCheck> FieldChecks { get; init; } = [];

    /// <summary>Whether the plan's offer-page part worked in the field check.</summary>
    public OfferPagesStatus OfferPages { get; init; } = OfferPagesStatus.NotUsed;

    /// <summary>The distinct offers on page 1 of the read without options; 0 when the board has none.</summary>
    public int FirstPageOffers { get; init; }

    /// <summary>
    /// The samples with a valid extraction answer in the field check. Not shown and not stored.
    /// </summary>
    public int ExtractedSamples { get; init; }

    /// <summary>
    /// True when at least one sample has a valid extraction answer and none of those answers has a company, a location, a
    /// required skill or a salary range: the plan reads something other than job offers. Not shown and not stored.
    /// </summary>
    public bool NotJobOffers { get; init; }

    /// <summary>
    /// The <see cref="BoardPlanDiagnostics.DetailContentEmpty"/> reason (#476) when the plan's CSS detail content gave no
    /// text on any sampled offer page and at least one answered: per-part match counts on the first such page, never its
    /// text. Null otherwise. Not shown and not stored.
    /// </summary>
    public BoardPlanDiagnostic? DetailContentEmpty { get; init; }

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

    /// <summary>
    /// The most samples whose fields are checked: at most this many offer pages are opened and extraction calls made.
    /// </summary>
    public const int OfferPageCap = 3;

    /// <summary>The field check's extraction call was refused by the setup's budget.</summary>
    public const string CostLimitReason = "cost_limit";

    /// <summary>The extraction step has no model configured.</summary>
    public const string ExtractionUnavailableReason = "extraction_unavailable";

    /// <summary>The extraction call failed.</summary>
    public const string ExtractionFailedReason = "extraction_failed";

    /// <summary>The extraction answer failed validation.</summary>
    public const string ExtractionInvalidReason = "extraction_invalid";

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
    private readonly IChatClient _extraction;
    private readonly IPromptProvider _prompts;
    private readonly Func<OfferSourceSettings, IPublicSourceFetcher> _createFetcher;

    /// <summary>
    /// Creates the test read; every listing and offer-page request goes through a <see cref="PublicSourceFetcher"/>.
    /// <paramref name="extraction"/> is the <see cref="LlmSteps.Extraction"/> client, used with the extraction prompt.
    /// </summary>
    public BoardTestRead(
        ICriteriaJudge judge,
        IChatClient extraction,
        IPromptProvider prompts,
        TelemetryHostResolver resolver,
        TimeProvider time,
        ILogger<PublicSourceFetcher>? logger = null,
        ISourceConnector? connector = null)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(time);
        _judge = judge ?? throw new ArgumentNullException(nameof(judge));
        _extraction = extraction ?? throw new ArgumentNullException(nameof(extraction));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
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
    public Task<BoardTestReadResult> RunAsync(
        OfferSourceSettings settings, ReadPlan plan, SourceCriteria criteria, BoardSetupBudget budget, CancellationToken cancellationToken) =>
        RunAsync(settings, plan, criteria, budget, null, cancellationToken);

    /// <summary>
    /// The same, with <paramref name="offerPages"/>: one setup's offer pages already fetched, shared by every test read of
    /// that setup, so no offer page is requested twice (#476).
    /// </summary>
    public async Task<BoardTestReadResult> RunAsync(
        OfferSourceSettings settings, ReadPlan plan, SourceCriteria criteria, BoardSetupBudget budget, OfferPageCache? offerPages,
        CancellationToken cancellationToken)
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
            result = await RunCoreAsync(settings, plan, criteria, cost, offerPages ?? new OfferPageCache(), cancellationToken).ConfigureAwait(false);
        }
        catch (CostLimitReachedException)
        {
            result = new BoardTestReadResult(BoardTestReadStatus.CostLimit, null, [], [], [], [], cost.Total);
        }

        activity?.SetTag("jobradar.board_test_read.outcome", result.StopCode ?? result.Status.ToString());
        activity?.SetTag("jobradar.board_test_read.calls", budget.Calls);
        activity?.SetTag("jobradar.board_test_read.usd", (double)budget.RoundedSpentUsd);
        activity?.SetTag("jobradar.board_test_read.offer_pages", result.OfferPages.ToString());
        activity?.SetTag("jobradar.board_test_read.fields_checked", result.FieldChecks.Count(c => c.Pay != FieldMark.NotChecked));
        activity?.SetTag("jobradar.board_test_read.fields_not_checked", result.FieldChecks.Count(c => c.Pay == FieldMark.NotChecked));
        activity?.SetTag("jobradar.board_test_read.pages_read", result.FieldChecks.Count(c => c is { FromPage: true, PageReason: null }));
        if (result.StopCode is { } code)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, code);
        }

        return result;
    }

    private async Task<BoardTestReadResult> RunCoreAsync(
        OfferSourceSettings settings, ReadPlan plan, SourceCriteria criteria, CostCounter cost, OfferPageCache offerPages, CancellationToken cancellationToken)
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
            catch (Exception exception) when (exception is SourceFetchFailedException or InvalidDataException or System.Xml.XmlException)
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
        var samples = Samples(baseRead, kept.Select(k => k.Read).ToList());
        var (checks, pages, extracted, jobLike, contentEmpty) = await CheckFieldsAsync(
                settings, plan, samples.Take(OfferPageCap).Select(s => s.Offer).ToList(), cost, offerPages, cancellationToken)
            .ConfigureAwait(false);
        return new BoardTestReadResult(
            BoardTestReadStatus.Read, verified, samples.Select(s => s.Sample).ToList(), applied, judgedAfter, dropped, cost.Total)
        {
            FieldChecks = checks,
            OfferPages = pages,
            FirstPageOffers = baseRead.FirstPageOffers,
            ExtractedSamples = extracted,
            NotJobOffers = extracted > 0 && jobLike == 0,
            DetailContentEmpty = pages == OfferPagesStatus.NotWorking ? contentEmpty : null,
        };
    }

    /// <summary>
    /// Opens each offer's page (when the plan has a detail part) or takes its listing content, then runs one extraction
    /// call on it, asking the budget first. Nothing is stored; the outcome is only marks and fixed reason codes.
    /// </summary>
    private async Task<(List<BoardFieldCheck> Checks, OfferPagesStatus Pages, int Extracted, int JobLike, BoardPlanDiagnostic? ContentEmpty)> CheckFieldsAsync(
        OfferSourceSettings settings, ReadPlan plan, List<SourceOffer> offers, CostCounter cost, OfferPageCache offerPages, CancellationToken cancellationToken)
    {
        var checks = new List<BoardFieldCheck>();
        var fromPage = plan.Detail is not null;
        using var fetcher = fromPage && offers.Count > 0 ? new CachedPageFetcher(offerPages, () => _createFetcher(settings)) : null;
        var reader = fetcher is null ? null : new BoardOfferPageReader(fetcher);
        BoardPlanDiagnostic? contentEmpty = null;
        PromptResolution? prompt = null;
        var unavailable = false;
        var extractedCount = 0;
        var jobLike = 0;
        foreach (var offer in offers)
        {
            var payload = offer.Payload;
            if (reader is not null)
            {
                OfferPageResult page;
                try
                {
                    page = await reader.ReadAsync(plan, offer, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    page = OfferPageResult.Failed(BoardOfferPageReader.FetchFailedReason);
                }

                if (contentEmpty is null
                    && page.Reason == BoardOfferPageReader.NotFoundOnPageReason
                    && plan.Detail!.Content.Kind == ContentLocatorKind.CssSelector
                    && fetcher!.Last is { } last)
                {
                    // The counts only: the body stays in the setup's cache and is never on the result.
                    contentEmpty = BoardPlanDiagnostics.DiagnoseDetailContent(plan.Detail.Content.Value, last.Uri, last.Body);
                }

                if (!page.Succeeded || PagePayload(offer.Payload, page.Content!) is not { } full)
                {
                    checks.Add(BoardFieldCheck.NotChecked(true, page.Reason ?? BoardOfferPageReader.NotFoundOnPageReason, null));
                    continue;
                }

                payload = full;
            }

            if (unavailable)
            {
                checks.Add(BoardFieldCheck.NotChecked(fromPage, null, ExtractionUnavailableReason));
                continue;
            }

            if (!cost.Budget.TryStartCall())
            {
                checks.Add(BoardFieldCheck.NotChecked(fromPage, null, CostLimitReason));
                continue;
            }

            prompt ??= await _prompts.GetAsync(EmbeddedPrompts.Extraction, cancellationToken).ConfigureAwait(false);
            ChatResponse response;
            try
            {
                response = await _extraction.GetResponseAsync(
                    ExtractionJob.Messages(payload, prompt.Text),
                    new ChatOptions { ResponseFormat = ExtractedOfferParser.ResponseFormat },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (LlmNotConfiguredException)
            {
                unavailable = true;
                checks.Add(BoardFieldCheck.NotChecked(fromPage, null, ExtractionUnavailableReason));
                continue;
            }
            catch (Exception exception) when (exception is LlmRequestFailedException or LlmInputTooLargeException)
            {
                checks.Add(BoardFieldCheck.NotChecked(fromPage, null, ExtractionFailedReason));
                continue;
            }

            if (ExtractionJob.ReportedCost(response) is { } spent)
            {
                cost.Total += spent;
                cost.Budget.Record(spent);
            }

            if (ExtractedOfferParser.Parse(response.Text, payload).Offer is not { } extracted)
            {
                checks.Add(BoardFieldCheck.NotChecked(fromPage, null, ExtractionInvalidReason));
                continue;
            }

            extractedCount++;
            if (extracted.Company is not null || extracted.Locations.Count > 0 || extracted.RequiredSkills.Count > 0 || extracted.SalaryRanges.Count > 0)
            {
                jobLike++;
            }

            checks.Add(new BoardFieldCheck(
                fromPage, null, null, Mark(extracted.SalaryRanges.Count), Mark(extracted.ContractTypes.Count), Mark(extracted.RequiredSkills.Count)));
        }

        var pages = !fromPage ? OfferPagesStatus.NotUsed
            : checks.Any(c => c.PageReason is null) ? OfferPagesStatus.Working
            : checks.Count > 0 ? OfferPagesStatus.NotWorking
            : OfferPagesStatus.NotUsed;
        return (checks, pages, extractedCount, jobLike, contentEmpty);
    }

    private static FieldMark Mark(int count) => count > 0 ? FieldMark.Found : FieldMark.NotFound;

    /// <summary>The extraction payload of a read page: the listing's url and title with the page as content, no listing HTML.</summary>
    private static string? PagePayload(string listingPayload, string content)
    {
        try
        {
            if (JsonNode.Parse(listingPayload) is not JsonObject listing)
            {
                return null;
            }

            var payload = new JsonObject
            {
                ["url"] = listing["url"]?.DeepClone(),
                ["title"] = listing["title"]?.DeepClone(),
                ["content"] = content,
            };
            return payload.ToJsonString();
        }
        catch (JsonException)
        {
            return null;
        }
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
    private static List<(SourceOffer Offer, BoardTestSample Sample)> Samples(ReadResult baseRead, IReadOnlyList<ReadResult> keptReads)
    {
        IEnumerable<SourceOffer> offers = keptReads.Count == 0 ? baseRead.Offers : keptReads[0].Offers;
        foreach (var other in keptReads.Skip(1))
        {
            var ids = other.Offers.Select(o => o.ExternalId).ToHashSet(StringComparer.Ordinal);
            offers = offers.Where(o => ids.Contains(o.ExternalId));
        }

        var samples = new List<(SourceOffer Offer, BoardTestSample Sample)>();
        foreach (var offer in offers)
        {
            if (samples.Count < MaxSamples && Sample(offer) is { } sample)
            {
                samples.Add((offer, sample));
            }
        }

        return samples;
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
        plan.Listing,
        plan.EmbeddedJsonSelector);

    private async Task<ReadResult> ReadAsync(OfferSourceSettings settings, ReadPlan plan, CancellationToken cancellationToken)
    {
        CountingFetcher? counter = null;
        var source = new GenericBoardOfferSource(settings, plan, s => counter = new CountingFetcher(_createFetcher(s)));
        var offers = new List<SourceOffer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var itemsOnLastAllowedPage = false;
        var firstPageOffers = 0;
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
                if (counter?.Pages <= 1)
                {
                    firstPageOffers++;
                }
            }
        }

        return new ReadResult(offers, itemsOnLastAllowedPage) { FirstPageOffers = firstPageOffers };
    }

    /// <summary>The distinct offers of one read, and whether its last allowed page still had entries (more may follow).</summary>
    private sealed record ReadResult(IReadOnlyList<SourceOffer> Offers, bool FilledCap)
    {
        /// <summary>The distinct offers read from the first listing page.</summary>
        public int FirstPageOffers { get; init; }
    }

    private sealed class CostCounter(BoardSetupBudget budget)
    {
        public BoardSetupBudget Budget { get; } = budget;

        public decimal Total { get; set; }
    }

    private sealed class CostLimitReachedException : Exception
    {
    }

    /// <summary>
    /// Offer pages through one setup's <see cref="OfferPageCache"/>: a URL already fetched gets its body or the same failure
    /// again with no request; the inner fetcher is made only when a page is first fetched.
    /// </summary>
    private sealed class CachedPageFetcher(OfferPageCache cache, Func<IPublicSourceFetcher> create) : IPublicSourceFetcher
    {
        private IPublicSourceFetcher? _inner;

        /// <summary>The last page answered with a body, for the per-part counts.</summary>
        public (Uri Uri, string Body)? Last { get; private set; }

        public async Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
        {
            Last = null;
            var body = await cache.GetAsync(uri, token => (_inner ??= create()).FetchAsync(uri, token), cancellationToken).ConfigureAwait(false);
            Last = (uri, body);
            return body;
        }

        public void Dispose() => _inner?.Dispose();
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

/// <summary>
/// The offer pages one board setup already fetched (#476), by absolute URL: the body, or the fetch failure. Shared by every
/// test read of that setup and dropped with it; never shown, logged or stored.
/// </summary>
public sealed class OfferPageCache
{
    private readonly Dictionary<string, (string? Body, SourceFetchFailedException? Failure)> _pages = new(StringComparer.Ordinal);

    internal async Task<string> GetAsync(Uri uri, Func<CancellationToken, Task<string>> fetch, CancellationToken cancellationToken)
    {
        var key = uri.AbsoluteUri;
        if (_pages.TryGetValue(key, out var known))
        {
            return known.Body ?? throw new SourceFetchFailedException(known.Failure!.Reason, known.Failure.Status);
        }

        try
        {
            var body = await fetch(cancellationToken).ConfigureAwait(false);
            _pages[key] = (body, null);
            return body;
        }
        catch (SourceFetchFailedException failure)
        {
            _pages[key] = (null, failure);
            throw;
        }
    }
}
