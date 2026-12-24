using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Core.Llm;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// The outcome of <see cref="BoardSetupAnalyzer.AnalyzeAsync"/>: a validated plan with its robots.txt warnings, or a
/// fixed <see cref="RefusalCode"/> (<see cref="BoardSetupRefusals"/>) and no plan.
/// </summary>
public sealed record BoardSetupResult(ReadPlan? Plan, IReadOnlyList<BoardSetupWarning> Warnings, string? RefusalCode)
{
    /// <summary>
    /// The internal cause of a refusal (<see cref="BoardSetupRefusalDetails"/>), for the log and the span only; null on a
    /// plan. Never shown on /sources.
    /// </summary>
    public string? RefusalDetail { get; init; }

    /// <summary>The pages this setup fetched (the address, robots.txt, hints, requested pages and dry-read pages).</summary>
    public int PagesOpened { get; init; }

    /// <summary>The plans this setup dry-read on their first listing page (#410).</summary>
    public int PlansTried { get; init; }

    /// <summary>
    /// The latest plan of this setup that was sent back only with <see cref="BoardPlanDiagnostics.DetailContentEmpty"/> (#479),
    /// with its warnings, when the accepted plan is another one: the caller may fall back to it (list only) when the accepted
    /// plan's own test read fails. Null when no such plan was kept.
    /// </summary>
    internal BoardSetupResult? ListOnlyFallback { get; init; }

    internal static BoardSetupResult Refuse(string code, string detail) => new(null, [], code) { RefusalDetail = detail };
}

/// <summary>A warning on an accepted plan: a fixed code, never a path.</summary>
public sealed record BoardSetupWarning(string Code)
{
    /// <summary>robots.txt disallows the plan's listing path for the app's user agent.</summary>
    public const string RobotsDisallowsListing = "robots_disallows_listing";

    /// <summary>robots.txt disallows the plan's offer page path for the app's user agent.</summary>
    public const string RobotsDisallowsDetail = "robots_disallows_detail";
}

/// <summary>The fixed refusal codes of <see cref="BoardSetupResult"/>.</summary>
public static class BoardSetupRefusals
{
    /// <summary>The board needs a sign-in (HTTP 401, or the model saw a sign-in page).</summary>
    public const string SignInRequired = "sign_in_required";

    /// <summary>The board refused the app (HTTP 403 or 429).</summary>
    public const string Blocked = "blocked";

    /// <summary>No offers were found: the test read of a plan read none (the analyzer itself never returns it).</summary>
    public const string NoOffers = "no_offers";

    /// <summary>
    /// The analyzer found no job list after exploring: the model saw no offers after it opened at least one further page
    /// (or the address had no same-host link to follow) and no <see cref="BoardSetupCorrections.ExploreFurther"/> correction
    /// or page was left, or the page cap was reached without a plan.
    /// </summary>
    public const string NoListingFound = "no_listing_found";

    /// <summary>
    /// No plan the model gave read an offer from its first listing page, within <see cref="BoardSetupAnalyzer.MaxCorrections"/>
    /// corrections and the page cap (#410).
    /// </summary>
    public const string PlanMatchedNothing = "plan_matched_nothing";

    /// <summary>
    /// The last plan the model gave read items, but the setup's plan check found none of its checked samples looks like a
    /// job offer (<see cref="BoardPlanDiagnostics.NotJobOffers"/>), within <see cref="BoardSetupAnalyzer.MaxCorrections"/>.
    /// </summary>
    public const string NotJobOffers = BoardPlanDiagnostics.NotJobOffers;

    /// <summary>The setup's <see cref="BoardSetupBudget"/> refused the next model call.</summary>
    public const string CostLimit = BoardSetupBudget.CostLimitCode;

    /// <summary>
    /// Anything else: a failed address fetch or call, a missing setting, or an answer that is invalid, off the board, an early
    /// <c>no_offers</c>, a repeated or unfetchable page, once the corrections are used up.
    /// </summary>
    public const string SetupFailed = "setup_failed";
}

/// <summary>
/// The fixed internal cause of a refusal, next to its public code: written on the span
/// (<see cref="BoardSetupAnalyzer.RefusalReasonTag"/>) and in the setup's refusal log line, never shown to the owner.
/// </summary>
public static class BoardSetupRefusalDetails
{
    /// <summary>The address is not an absolute http(s) URL.</summary>
    public const string AddressInvalid = "address_invalid";

    /// <summary>The board needs a sign-in.</summary>
    public const string SignInRequired = "sign_in_required";

    /// <summary>The board refused the app (HTTP 403 or 429).</summary>
    public const string Blocked = "blocked";

    /// <summary>A page could not be fetched.</summary>
    public const string FetchFailed = "fetch_failed";

    /// <summary>The model's answers were rejected until no correction was left.</summary>
    public const string AnswerInvalid = "answer_invalid";

    /// <summary>A plan that matched nothing, an early <c>no_offers</c>, a repeated or unfetchable page, once no correction was left.</summary>
    public const string CorrectionsExhausted = "corrections_exhausted";

    /// <summary>The model saw no job list after exploring.</summary>
    public const string NoListingFound = "no_listing_found";

    /// <summary>The page cap was reached.</summary>
    public const string PageCap = "page_cap";

    /// <summary>The setup's budget refused the next model call.</summary>
    public const string CostLimit = "cost_limit";

    /// <summary>The board-setup model or its key is not configured.</summary>
    public const string ModelNotConfigured = "model_not_configured";

    /// <summary>The model call failed.</summary>
    public const string CallFailed = "call_failed";

    /// <summary>The request was over the step's input limit and was not sent.</summary>
    public const string InputTooLarge = "input_too_large";

    /// <summary>Any other failure.</summary>
    public const string Unexpected = "unexpected";

    /// <summary>The test read's feed could not be parsed.</summary>
    public const string FeedUnreadable = "feed_unreadable";

    /// <summary>The test read's response had invalid data.</summary>
    public const string DataInvalid = "data_invalid";

    /// <summary>The test read read no offers.</summary>
    public const string NoOffers = "no_offers";

    /// <summary>The test read found items, but none looked like a job offer, once no correction was left.</summary>
    public const string NotJobOffers = "not_job_offers";
}

/// <summary>
/// The fixed reasons on the <c>correction:</c> line of the next board-setup call, sent instead of ending the setup while
/// <see cref="BoardSetupAnalyzer.MaxCorrections"/> lasts. Never page text or the rejected answer.
/// </summary>
public static class BoardSetupCorrections
{
    /// <summary>The answer was not valid JSON, had extra or missing keys, or an unknown outcome or open_kind.</summary>
    public const string AnswerInvalid = "answer_invalid";

    /// <summary>An <c>open_url</c> or a plan URL was not on the address's host.</summary>
    public const string UrlOffHost = "url_off_host";

    /// <summary>The plan broke a <see cref="ReadPlan"/> rule, or a search option named an unknown criterion id.</summary>
    public const string PlanInvalid = "plan_invalid";

    /// <summary>
    /// The <c>open_url</c> is the address, the latest listing or offer page, robots.txt, a page fetched with no body (a
    /// failed fetch or hint), or any page already fetched once <see cref="BoardSetupAnalyzer.MaxPagesFromMemory"/> pages were
    /// served from memory. Other pages already fetched come back from memory instead.
    /// </summary>
    public const string PageAlreadyOpened = "page_already_opened";

    /// <summary>The requested page could not be fetched.</summary>
    public const string PageFetchFailed = "page_fetch_failed";

    /// <summary><c>no_offers</c> came before a likely listing link was opened, with pages left.</summary>
    public const string ExploreFurther = "explore_further";

    /// <summary>The answer was cut off at the output limit (finish reason length) and was not read: answer again, shorter (#479).</summary>
    public const string AnswerTruncated = "answer_truncated";

    /// <summary>Every code, in a fixed order.</summary>
    public static IReadOnlyList<string> All { get; } = [AnswerInvalid, UrlOffHost, PlanInvalid, PageAlreadyOpened, PageFetchFailed, ExploreFurther, AnswerTruncated];
}

/// <summary>
/// Works out a <see cref="ReadPlan"/> for a job board from its own pages, on the <see cref="LlmSteps.BoardSetup"/> step
/// (marked as profile data, so ZDR). It fetches at most <see cref="MaxPages"/> pages through
/// <see cref="PublicSourceFetcher"/>: the address, robots.txt, at most <see cref="MaxHints"/> same-host feed and API hints,
/// and then, one at a time, the same-host pages the model asks to open (a job list, an offer page) until it answers with a
/// plan or a refusal. Calls after the first carry the address page, the latest listing and offer pages opened, then the
/// feed and API hint pages, up to <see cref="MaxPagesPerCall"/>, with the hints left out listed as <c>available_pages</c>,
/// and the list of opened URLs. A page already fetched but not in those slots is served from memory when asked for again,
/// at most <see cref="MaxPagesFromMemory"/> times. Page text reaches the model only inside an untrusted-data fence. Only a plan that is schema-valid,
/// passes <see cref="ReadPlan"/> validation, stays on the address's host and maps its search options to the owner's
/// criterion ids is accepted. Never throws except on the caller's own cancellation. Its span carries codes and counts only.
/// </summary>
public sealed partial class BoardSetupAnalyzer
{
    /// <summary>The most pages fetched in one <see cref="AnalyzeAsync"/> call.</summary>
    public const int MaxPages = 10;

    /// <summary>The most feed and API hint pages fetched before the first call.</summary>
    public const int MaxHints = 3;

    /// <summary>The most pages one call carries: the first call's address, robots.txt and hints.</summary>
    public const int MaxPagesPerCall = 2 + MaxHints;

    /// <summary>
    /// The size target of one page sent to the model, after <see cref="PageReducer"/>, which keeps the first whole items of
    /// each long run of linked siblings (the offer list) before it spends the rest on other markup, so a filter panel or a
    /// search form before the offers no longer pushes them out. <see cref="MaxPagesPerCall"/> pages at this target,
    /// JSON-escaped at worst (6 bytes a character), plus the prompt and schema stay under the default
    /// <see cref="LlmLimits.BoardSetup"/> input limit, and the setup's calls stay within its USD cap.
    /// </summary>
    public const int PageCharTarget = 10_000;

    /// <summary>The name of the analyzer's span.</summary>
    public const string SpanName = "board-setup";

    /// <summary>The span tag holding the outcome: <c>success</c> or a <see cref="BoardSetupRefusals"/> code.</summary>
    public const string OutcomeTag = "jobradar.board_setup.outcome";

    /// <summary>The span tag holding a refusal's <see cref="BoardSetupRefusalDetails"/> code; absent on success.</summary>
    public const string RefusalReasonTag = "jobradar.board_setup.refusal_reason";

    /// <summary>The fetcher's source name: fixed, so the fetch span and logs never carry the address.</summary>
    public const string FetcherName = "board-setup";

    /// <summary>The span tag holding how many pages were opened on the model's request.</summary>
    public const string RequestedPagesTag = "jobradar.board_setup.requested_pages";

    /// <summary>
    /// The most correction messages in one setup, shared by every kind (#410, #449): a plan whose first listing page gives
    /// no offers, an answer the app rejects or that was cut off at the output limit, an early <c>no_offers</c>, a repeated or
    /// unfetchable page each go back to the
    /// model with a fixed reason, at most this many times in all, so a setup makes at most <c>1 + MaxCorrections</c>
    /// calls that were not page openings.
    /// </summary>
    public const int MaxCorrections = 2;

    /// <summary>
    /// The most <c>open_page</c> requests in one setup answered from a page already fetched (no fetch, no page of the cap,
    /// no correction); later ones get <see cref="BoardSetupCorrections.PageAlreadyOpened"/>.
    /// </summary>
    public const int MaxPagesFromMemory = 3;

    /// <summary>The span tag holding how many correction messages were sent.</summary>
    public const string CorrectionsTag = "jobradar.board_setup.corrections";

    /// <summary>The span tag holding the last dry read's result: <c>offers</c> or a <see cref="BoardPlanDiagnostics"/> code.</summary>
    public const string DryReadTag = "jobradar.board_setup.dry_read";

    private const string OpenPageOutcome = "open_page";
    private const string ListingKind = "listing";
    private const string OfferKind = "offer";

    private const string SchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["outcome", "plan", "open_url", "open_kind"],
          "properties": {
            "outcome": { "type": "string", "enum": ["plan", "sign_in_required", "no_offers", "open_page"] },
            "open_url": { "type": ["string", "null"] },
            "open_kind": { "type": ["string", "null"], "enum": ["listing", "offer", null] },
            "plan": {
              "type": ["object", "null"],
              "additionalProperties": false,
              "required": ["method", "listingUrlTemplate", "paging", "items", "searchOptions", "detail", "listing", "embeddedJsonSelector"],
              "properties": {
                "method": { "type": "string", "enum": ["JsonApi", "Feed", "HtmlListing"] },
                "listingUrlTemplate": { "type": "string" },
                "embeddedJsonSelector": { "type": ["string", "null"] },
                "paging": {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["start", "step", "maxPages"],
                  "properties": { "start": { "type": "integer" }, "step": { "type": "integer" }, "maxPages": { "type": "integer" } }
                },
                "items": {
                  "type": ["object", "null"],
                  "additionalProperties": false,
                  "required": ["itemsPath", "idPath", "urlPath", "titlePath", "contentPath"],
                  "properties": {
                    "itemsPath": { "type": "string" },
                    "idPath": { "type": "string" },
                    "urlPath": { "type": "string" },
                    "titlePath": { "type": ["string", "null"] },
                    "contentPath": { "type": ["string", "null"] }
                  }
                },
                "searchOptions": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["parameter", "value", "criterionId"],
                    "properties": { "parameter": { "type": "string" }, "value": { "type": "string" }, "criterionId": { "type": "string" } }
                  }
                },
                "detail": {
                  "type": ["object", "null"],
                  "additionalProperties": false,
                  "required": ["urlPath", "urlTemplate", "content"],
                  "properties": {
                    "urlPath": { "type": ["string", "null"] },
                    "urlTemplate": { "type": ["string", "null"] },
                    "content": {
                      "type": "object",
                      "additionalProperties": false,
                      "required": ["kind", "value"],
                      "properties": { "kind": { "type": "string", "enum": ["JsonPath", "CssSelector"] }, "value": { "type": "string" } }
                    }
                  }
                },
                "listing": {
                  "type": ["object", "null"],
                  "additionalProperties": false,
                  "required": ["itemSelector", "linkSelector", "titleSelector", "contentSelector", "nextPageSelector"],
                  "properties": {
                    "itemSelector": { "type": "string" },
                    "linkSelector": { "type": "string" },
                    "titleSelector": { "type": ["string", "null"] },
                    "contentSelector": { "type": ["string", "null"] },
                    "nextPageSelector": { "type": ["string", "null"] }
                  }
                }
              }
            }
          }
        }
        """;

    private readonly IChatClient _client;
    private readonly IPromptProvider _prompts;
    private readonly string _userAgent;
    private readonly Func<OfferSourceSettings, IPublicSourceFetcher> _createFetcher;

    /// <summary>Creates the analyzer over the shared fetcher factory and the app's user agent.</summary>
    public BoardSetupAnalyzer(IChatClient client, IPromptProvider prompts, string userAgent, PublicSourceFetcherFactory fetchers)
        : this(client, prompts, userAgent, (Func<OfferSourceSettings, IPublicSourceFetcher>)(fetchers ?? throw new ArgumentNullException(nameof(fetchers))).Create)
    {
    }

    internal BoardSetupAnalyzer(IChatClient client, IPromptProvider prompts, string userAgent, Func<OfferSourceSettings, IPublicSourceFetcher> createFetcher)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentException.ThrowIfNullOrWhiteSpace(userAgent);
        ArgumentNullException.ThrowIfNull(createFetcher);
        _client = client;
        _prompts = prompts;
        _userAgent = userAgent;
        _createFetcher = createFetcher;
    }

    /// <summary>The JSON schema the model must answer with, sent as the response format.</summary>
    public static ChatResponseFormat ResponseFormat { get; } = ChatResponseFormat.ForJsonSchema(
        JsonDocument.Parse(SchemaJson).RootElement.Clone(),
        "board_setup",
        "A read plan for one job board, or a refusal.");

    /// <summary>The embedded prompt, from <c>Ingestion/Prompts/board-setup.md</c>.</summary>
    public static string SystemPrompt { get; } = LoadPrompt();

    /// <summary>
    /// Works out a read plan for the board at <paramref name="address"/> for the owner's <paramref name="criteria"/>,
    /// asking <paramref name="budget"/> before each model call: at its cap the setup stops with
    /// <see cref="BoardSetupRefusals.CostLimit"/> and no plan.
    /// </summary>
    public Task<BoardSetupResult> AnalyzeAsync(Uri address, SourceCriteria criteria, BoardSetupBudget budget, CancellationToken cancellationToken) =>
        AnalyzeAsync(address, criteria, budget, planCheck: null, cancellationToken);

    /// <summary>
    /// As <see cref="AnalyzeAsync(Uri, SourceCriteria, BoardSetupBudget, CancellationToken)"/>, and each plan whose dry read
    /// found offers is passed to <paramref name="planCheck"/>: null accepts it, a diagnostic sends the plan back to the model
    /// with that fixed reason under the same <see cref="MaxCorrections"/>. When the corrections run out after a
    /// <see cref="BoardPlanDiagnostics.NotJobOffers"/> result, the setup ends with <see cref="BoardSetupRefusals.NotJobOffers"/>;
    /// after a <see cref="BoardPlanDiagnostics.DetailContentEmpty"/> result, the latest plan is accepted (list only). The
    /// latest plan sent back with <see cref="BoardPlanDiagnostics.DetailContentEmpty"/> is kept with its warnings (#479): any
    /// later ending other than <see cref="BoardSetupRefusals.SignInRequired"/>, <see cref="BoardSetupRefusals.Blocked"/> or
    /// <see cref="BoardSetupRefusals.NotJobOffers"/> returns that plan (list only) instead of a refusal.
    /// </summary>
    public async Task<BoardSetupResult> AnalyzeAsync(
        Uri address, SourceCriteria criteria, BoardSetupBudget budget, Func<ReadPlan, CancellationToken, Task<BoardPlanDiagnostic?>>? planCheck,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(criteria);
        ArgumentNullException.ThrowIfNull(budget);
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        var run = new Run(budget);
        var result = await RunAsync(address, criteria, run, planCheck, activity, cancellationToken).ConfigureAwait(false);
        if (run.Kept is { } kept)
        {
            // A plan that read the list stays the answer unless the board itself refused (#479).
            result = result.Plan is null
                ? result.RefusalCode is BoardSetupRefusals.SignInRequired or BoardSetupRefusals.Blocked or BoardSetupRefusals.NotJobOffers ? result : kept
                : ReferenceEquals(result.Plan, kept.Plan) ? result : result with { ListOnlyFallback = kept };
        }

        result = result with
        {
            PagesOpened = run.Fetched,
            PlansTried = run.DryReads,
        };
        activity?.SetTag(OutcomeTag, result.RefusalCode ?? "success");
        if (result.Plan is { } plan)
        {
            activity?.SetTag("jobradar.board_setup.plan_kind", plan.Method.ToString());
        }

        activity?.SetTag("jobradar.board_setup.pages", run.Fetched);
        activity?.SetTag(RequestedPagesTag, run.Requested);
        activity?.SetTag(CorrectionsTag, run.Corrections);
        if (run.LastDryRead is { } dryRead)
        {
            activity?.SetTag(DryReadTag, dryRead);
        }
        activity?.SetTag("jobradar.board_setup.warnings", result.Warnings.Count);
        activity?.SetTag("jobradar.board_setup.search_options", result.Plan?.SearchOptions.Count ?? 0);
        activity?.SetTag("jobradar.board_setup.calls", budget.Calls);
        activity?.SetTag("jobradar.board_setup.usd", (double)budget.RoundedSpentUsd);
        if (result.RefusalCode is { } code)
        {
            activity?.SetTag(RefusalReasonTag, result.RefusalDetail);
            activity?.SetStatus(ActivityStatusCode.Error, code);
        }

        return result;
    }

    private async Task<BoardSetupResult> RunAsync(
        Uri address, SourceCriteria criteria, Run run, Func<ReadPlan, CancellationToken, Task<BoardPlanDiagnostic?>>? planCheck, Activity? activity,
        CancellationToken cancellationToken)
    {
        if (!address.IsAbsoluteUri || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
        {
            return BoardSetupResult.Refuse(BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.AddressInvalid);
        }

        var host = address.IdnHost.ToLowerInvariant();
        var settings = new OfferSourceSettings(FetcherName, FetcherName, _userAgent, 30, TimeSpan.FromDays(1), null);
        using var fetcher = _createFetcher(settings);
        var pages = new List<Page>();

        string addressPage;
        try
        {
            addressPage = await FetchAsync(fetcher, address, run, cancellationToken).ConfigureAwait(false);
        }
        catch (SourceFetchFailedException failure)
        {
            return failure.Status switch
            {
                401 => BoardSetupResult.Refuse(BoardSetupRefusals.SignInRequired, BoardSetupRefusalDetails.SignInRequired),
                403 or 429 => BoardSetupResult.Refuse(BoardSetupRefusals.Blocked, BoardSetupRefusalDetails.Blocked),
                _ => BoardSetupResult.Refuse(BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.FetchFailed),
            };
        }

        pages.Add(new Page("address", address, addressPage));
        var bodies = new Dictionary<string, string>(StringComparer.Ordinal) { [address.AbsoluteUri] = addressPage };

        var robotsUri = new Uri(address, "/robots.txt");
        var robots = RobotsTxt.Empty;
        try
        {
            var robotsText = await FetchAsync(fetcher, robotsUri, run, cancellationToken).ConfigureAwait(false);
            robots = RobotsTxt.Parse(robotsText);
            bodies[robotsUri.AbsoluteUri] = robotsText;
            pages.Add(new Page("robots", robotsUri, robotsText));
        }
        catch (SourceFetchFailedException)
        {
            // A missing robots.txt means no rules.
        }

        var fetched = new HashSet<Uri> { address, robotsUri };
        foreach (var (kind, hint) in Hints(addressPage, address, host).Where(h => h.Uri != address && h.Uri != robotsUri).Take(MaxHints))
        {
            fetched.Add(hint);
            try
            {
                var body = await FetchAsync(fetcher, hint, run, cancellationToken).ConfigureAwait(false);
                bodies[hint.AbsoluteUri] = body;
                pages.Add(new Page(kind, hint, body));
            }
            catch (SourceFetchFailedException)
            {
                // A hint that can't be read is left out.
            }
        }

        try
        {
            var prompt = await _prompts.GetAsync(EmbeddedPrompts.BoardSetup, cancellationToken).ConfigureAwait(false);
            prompt.SetTags(activity);
            var addressAsPage = pages[0];
            var opened = new List<Uri>();
            Page? listing = null;
            Page? offer = null;
            var carried = (IReadOnlyList<Page>)pages;
            IReadOnlyList<Uri> available = [];
            var hints = pages.Where(p => p.Kind is not ("address" or "robots")).ToList();
            Correction? correction = null;
            string? correctionCode = null;
            var dryReadFetcher = new DryReadFetcher(fetcher, bodies, run);

            // One more call with a fixed reason, while the corrections shared with the dry read (#410) last.
            bool Correct(string code)
            {
                if (run.Corrections >= MaxCorrections)
                {
                    return false;
                }

                run.Corrections++;
                correctionCode = code;
                return true;
            }

            while (true)
            {
                var (text, truncated) = await AskAsync(
                    prompt.Text, address, criteria, carried, opened, available, correction, correctionCode, run.Budget, cancellationToken).ConfigureAwait(false);
                correctionCode = null;
                if (truncated)
                {
                    // An answer cut off at the output limit is never read, even when it parses (#479).
                    if (Correct(BoardSetupCorrections.AnswerTruncated))
                    {
                        continue;
                    }

                    return BoardSetupResult.Refuse(BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.AnswerInvalid);
                }

                var answer = Parse(text, host, criteria);
                if (answer.Rejection is { } rejection)
                {
                    if (Correct(rejection))
                    {
                        continue;
                    }

                    return BoardSetupResult.Refuse(BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.AnswerInvalid);
                }

                if (answer.Refusal == BoardSetupRefusals.NoOffers)
                {
                    // "No offers" counts only after the model followed a link, or when there was none to follow.
                    var early = run.Requested == 0 && HasSameHostLink(addressPage, address, host);
                    var pageLeft = run.Fetched < MaxPages - (run.DryReads == 0 ? 1 : 0);
                    if ((early || run.Requested == 1) && pageLeft && Correct(BoardSetupCorrections.ExploreFurther))
                    {
                        continue;
                    }

                    return early
                        ? BoardSetupResult.Refuse(BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.CorrectionsExhausted)
                        : BoardSetupResult.Refuse(BoardSetupRefusals.NoListingFound, BoardSetupRefusalDetails.NoListingFound);
                }

                if (answer.Refusal is { } refusal)
                {
                    return BoardSetupResult.Refuse(refusal, BoardSetupRefusalDetails.SignInRequired);
                }

                if (answer.Plan is { } plan)
                {
                    // The dry read: the plan's first listing page, no offer page, no next page, no model call (#410).
                    var (offers, reason) = await BoardPlanDiagnostics.DryReadAsync(plan, settings, dryReadFetcher, cancellationToken).ConfigureAwait(false);
                    run.DryReads++;
                    run.LastDryRead = reason?.Code ?? "offers";
                    if (offers > 0)
                    {
                        reason = planCheck is null ? null : await planCheck(plan, cancellationToken).ConfigureAwait(false);
                        if (reason is null)
                        {
                            return new BoardSetupResult(plan, Warnings(plan, offer?.Uri, robots), null);
                        }

                        run.LastDryRead = reason.Code;
                    }

                    if (run.Corrections >= MaxCorrections)
                    {
                        if (reason!.Code == BoardPlanDiagnostics.DetailContentEmpty)
                        {
                            // Offer pages answered but gave no text (#476): accepted as list only, as before the correction.
                            run.Kept = new BoardSetupResult(plan, Warnings(plan, offer?.Uri, robots), null);
                            return run.Kept;
                        }

                        return reason.Code == BoardPlanDiagnostics.NotJobOffers
                            ? BoardSetupResult.Refuse(BoardSetupRefusals.NotJobOffers, BoardSetupRefusalDetails.NotJobOffers)
                            : BoardSetupResult.Refuse(BoardSetupRefusals.PlanMatchedNothing, BoardSetupRefusalDetails.CorrectionsExhausted);
                    }

                    if (reason!.Code == BoardPlanDiagnostics.DetailContentEmpty)
                    {
                        // Kept as the list-only fallback of any later ending not about the board (#479).
                        run.Kept = new BoardSetupResult(plan, Warnings(plan, offer?.Uri, robots), null);
                    }

                    run.Corrections++;
                    correction = new Correction(plan, reason);
                    continue;
                }

                var next = answer.OpenUrl!;
                if (fetched.Contains(next)
                    && next != address && next != listing?.Uri && next != offer?.Uri && next != robotsUri
                    && run.FromMemory < MaxPagesFromMemory
                    && bodies.TryGetValue(next.AbsoluteUri, out var remembered))
                {
                    // A page already fetched but not in this message's slots comes back from memory: no fetch, no page, no correction.
                    run.FromMemory++;
                    var hintIndex = hints.FindIndex(h => h.Uri == next);
                    if (hintIndex >= 0)
                    {
                        var hintPage = hints[hintIndex];
                        hints.RemoveAt(hintIndex);
                        hints.Insert(0, hintPage);
                    }
                    else if (answer.OpenKind == OfferKind)
                    {
                        offer = new Page(OfferKind, next, remembered);
                    }
                    else
                    {
                        listing = new Page(ListingKind, next, remembered);
                    }

                    (carried, available) = Carry(addressAsPage, listing, offer, hints);
                    continue;
                }

                if (!fetched.Add(next))
                {
                    if (Correct(BoardSetupCorrections.PageAlreadyOpened))
                    {
                        continue;
                    }

                    return BoardSetupResult.Refuse(BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.CorrectionsExhausted);
                }

                // Until the first dry read, one page of the cap stays free for it.
                if (run.Fetched >= MaxPages - (run.DryReads == 0 ? 1 : 0))
                {
                    return BoardSetupResult.Refuse(BoardSetupRefusals.NoListingFound, BoardSetupRefusalDetails.PageCap);
                }

                string openedBody;
                try
                {
                    openedBody = await FetchAsync(fetcher, next, run, cancellationToken).ConfigureAwait(false);
                }
                catch (SourceFetchFailedException)
                {
                    // The failed page still counts against the cap and stays in `fetched`; the model sees it was tried.
                    opened.Add(next);
                    if (Correct(BoardSetupCorrections.PageFetchFailed))
                    {
                        continue;
                    }

                    return BoardSetupResult.Refuse(BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.CorrectionsExhausted);
                }

                bodies[next.AbsoluteUri] = openedBody;
                var page = new Page(answer.OpenKind!, next, openedBody);
                run.Requested++;
                opened.Add(next);
                if (answer.OpenKind == OfferKind)
                {
                    offer = page;
                }
                else
                {
                    listing = page;
                }

                (carried, available) = Carry(addressAsPage, listing, offer, hints);
            }
        }
        catch (CostLimitReachedException)
        {
            return BoardSetupResult.Refuse(BoardSetupRefusals.CostLimit, BoardSetupRefusalDetails.CostLimit);
        }
        catch (PageCapReachedException)
        {
            // No page left under the cap for a needed dry read.
            return BoardSetupResult.Refuse(BoardSetupRefusals.PlanMatchedNothing, BoardSetupRefusalDetails.PageCap);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A failed call, a missing setting or a request over the input limit: never a correction.
            return BoardSetupResult.Refuse(BoardSetupRefusals.SetupFailed, exception switch
            {
                LlmNotConfiguredException => BoardSetupRefusalDetails.ModelNotConfigured,
                LlmRequestFailedException => BoardSetupRefusalDetails.CallFailed,
                LlmInputTooLargeException => BoardSetupRefusalDetails.InputTooLarge,
                SourceFetchFailedException => BoardSetupRefusalDetails.FetchFailed,
                _ => BoardSetupRefusalDetails.Unexpected,
            });
        }
    }

    /// <summary>
    /// The pages of a call after the first: the address, the latest listing, the latest offer, then the hint pages in their
    /// order, up to <see cref="MaxPagesPerCall"/>; the hints left out are listed by URL as available.
    /// </summary>
    private static (IReadOnlyList<Page> Carried, IReadOnlyList<Uri> Available) Carry(Page address, Page? listing, Page? offer, List<Page> hints)
    {
        var carried = new[] { address, listing, offer }.OfType<Page>().ToList();
        var slots = Math.Max(0, MaxPagesPerCall - carried.Count);
        carried.AddRange(hints.Take(slots));
        return (carried, hints.Skip(slots).Select(h => h.Uri).ToList());
    }

    private static async Task<string> FetchAsync(IPublicSourceFetcher fetcher, Uri uri, Run run, CancellationToken cancellationToken)
    {
        if (run.Fetched >= MaxPages)
        {
            throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.Transport);
        }

        run.Fetched++;
        return await fetcher.FetchAsync(uri, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string? Text, bool Truncated)> AskAsync(
        string systemPrompt, Uri address, SourceCriteria criteria, IReadOnlyList<Page> pages, IReadOnlyList<Uri> opened, IReadOnlyList<Uri> available,
        Correction? correction, string? correctionCode, BoardSetupBudget budget, CancellationToken cancellationToken)
    {
        if (!budget.TryStartCall())
        {
            throw new CostLimitReachedException();
        }

        ChatMessage[] messages = [new(ChatRole.System, systemPrompt), new(ChatRole.User, UserMessage(address, criteria, pages, opened, correction, correctionCode, available))];
        var options = new ChatOptions { ResponseFormat = ResponseFormat }.WithProfileData();
        var response = await _client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        budget.Record(response);
        return (response.Text, response.FinishReason == ChatFinishReason.Length);
    }

    /// <summary>
    /// The user message: the address, the criteria as JSON, the URLs already opened on the model's request (when any), the
    /// hint pages already fetched but not carried (<c>available_pages</c>, when any) and each reduced page inside an
    /// untrusted-data fence. After a plan whose first listing page gave no offers it also carries
    /// that plan's JSON and the fixed reason (<see cref="BoardPlanDiagnostic.Sentence"/>), outside the fences, never page text.
    /// After an answer the app couldn't use it carries a <c>correction:</c> line with a <see cref="BoardSetupCorrections"/>
    /// code, never the rejected answer.
    /// </summary>
    internal static string UserMessage(
        Uri address, SourceCriteria criteria, IReadOnlyList<Page> pages, IReadOnlyList<Uri>? opened = null, Correction? correction = null,
        string? correctionCode = null, IReadOnlyList<Uri>? available = null)
    {
        var texts = pages.Select(p => PageReducer.Reduce(p.Text, PageCharTarget)).ToList();
        string boundary;
        do
        {
            boundary = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        }
        while (texts.Any(t => t.Contains(boundary, StringComparison.OrdinalIgnoreCase))
            || address.AbsoluteUri.Contains(boundary, StringComparison.OrdinalIgnoreCase)
            || pages.Any(p => p.Uri.AbsoluteUri.Contains(boundary, StringComparison.OrdinalIgnoreCase))
            || (available?.Any(u => u.AbsoluteUri.Contains(boundary, StringComparison.OrdinalIgnoreCase)) ?? false));

        var builder = new StringBuilder();
        builder.Append("address: ").Append(address.AbsoluteUri).Append('\n');
        builder.Append("criteria: ").Append(JsonSerializer.Serialize(criteria.Criteria.Select(c => new { id = c.Id, kind = c.Kind.ToString(), description = c.Description }))).Append('\n');
        if (opened is { Count: > 0 })
        {
            builder.Append("opened_pages: ").Append(JsonSerializer.Serialize(opened.Select(u => u.AbsoluteUri))).Append('\n');
        }

        if (available is { Count: > 0 })
        {
            builder.Append("available_pages: ").Append(JsonSerializer.Serialize(available.Select(u => u.AbsoluteUri))).Append('\n');
        }

        if (correction is not null)
        {
            builder.Append("previous_plan: ").Append(correction.Plan.ToJson()).Append('\n');
            builder.Append(correction.Reason.Code switch
            {
                BoardPlanDiagnostics.NotJobOffers => "previous_plan_result: its test read found items, but not job offers: ",
                BoardPlanDiagnostics.DetailContentEmpty => "previous_plan_result: its offer pages were read, but gave no text: ",
                _ => "previous_plan_result: its first listing page gave no offers: ",
            })
                .Append(correction.Reason.Sentence()).Append('\n');
        }

        if (correctionCode is not null)
        {
            builder.Append("correction: ").Append(correctionCode).Append('\n');
        }

        builder.Append('\n');
        for (var i = 0; i < pages.Count; i++)
        {
            builder.Append("<untrusted_data id=\"").Append(boundary).Append("\" page=\"").Append(pages[i].Kind)
                .Append("\" url=\"").Append(pages[i].Uri.AbsoluteUri).Append("\">\n");
            builder.Append(texts[i]).Append('\n');
            builder.Append("</untrusted_data id=\"").Append(boundary).Append("\">\n\n");
        }

        return builder.ToString();
    }

    /// <summary>Same-host feed links and API hints of <paramref name="page"/>, in page order, without repeats.</summary>
    internal static IEnumerable<(string Kind, Uri Uri)> Hints(string page, Uri address, string host)
    {
        var found = new List<(int At, string Kind, Uri Uri)>();
        foreach (Match tag in LinkTag().Matches(page))
        {
            var attributes = tag.Value;
            if (Attribute(attributes, "rel") is { } rel && rel.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("alternate", StringComparer.OrdinalIgnoreCase)
                && Attribute(attributes, "type") is { } type
                && (type.Equals("application/rss+xml", StringComparison.OrdinalIgnoreCase) || type.Equals("application/atom+xml", StringComparison.OrdinalIgnoreCase))
                && Attribute(attributes, "href") is { } href && Resolve(address, href, host) is { } feed)
            {
                found.Add((tag.Index, "feed", feed));
            }
        }

        foreach (Match reference in Reference().Matches(page))
        {
            if (Resolve(address, System.Net.WebUtility.HtmlDecode(reference.Groups["value"].Value), host) is { } uri && IsApiHint(uri))
            {
                found.Add((reference.Index, "api_hint", uri));
            }
        }

        var seen = new HashSet<Uri>();
        return found.OrderBy(f => f.At).Where(f => seen.Add(f.Uri)).Select(f => (f.Kind, f.Uri)).ToList();
    }

    /// <summary>Whether <paramref name="page"/> has an <c>&lt;a href&gt;</c> to a same-host page other than the address.</summary>
    internal static bool HasSameHostLink(string page, Uri address, string host)
    {
        foreach (Match tag in AnchorTag().Matches(page))
        {
            if (Attribute(tag.Value, "href") is { } href && Resolve(address, href, host) is { } uri
                && !string.Equals(uri.GetLeftPart(UriPartial.Query), address.GetLeftPart(UriPartial.Query), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Path segments of links that apply for an offer or redirect elsewhere: never an API hint.</summary>
    private static readonly string[] ActionSegments = ["apply", "go", "redirect", "out", "click"];

    /// <summary>Whether a link looks like an API (a <c>.json</c> ending or an <c>api</c> segment) and not like an apply or redirect action.</summary>
    private static bool IsApiHint(Uri uri)
    {
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return (uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || segments.Contains("api", StringComparer.OrdinalIgnoreCase))
            && !segments.Any(s => ActionSegments.Contains(s, StringComparer.OrdinalIgnoreCase));
    }

    private static string? Attribute(string tag, string name)
    {
        var match = Regex.Match(tag, $@"\b{name}\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return match.Success ? System.Net.WebUtility.HtmlDecode(match.Groups["v"].Value) : null;
    }

    private static Uri? Resolve(Uri address, string value, string host) =>
        Uri.TryCreate(address, value.Trim(), out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.UserInfo.Length == 0
        && string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase)
            ? uri
            : null;

    private static bool OnHost(string? url, string host) =>
        url is not null
        && Uri.TryCreate(url.Replace(ReadPlan.PageToken, "1", StringComparison.Ordinal).Replace(ReadPlan.IdToken, "1", StringComparison.Ordinal), UriKind.Absolute, out var uri)
        && string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="url"/> is an absolute URL whose host is not exactly <paramref name="host"/>.</summary>
    private static bool OffHost(string url, string host) =>
        Uri.TryCreate(url.Replace(ReadPlan.PageToken, "1", StringComparison.Ordinal).Replace(ReadPlan.IdToken, "1", StringComparison.Ordinal), UriKind.Absolute, out var uri)
        && !string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Validates one answer. One that breaks the schema, a ReadPlan rule, the host or the criterion ids, or asks to open a
    /// URL that is not http(s) on exactly the address's host, comes back with only its <see cref="Answer.Rejection"/> code
    /// (<see cref="BoardSetupCorrections"/>).
    /// </summary>
    internal static Answer Parse(string? text, string host, SourceCriteria criteria)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Answer.Reject(BoardSetupCorrections.AnswerInvalid);
        }

        try
        {
            if (JsonNode.Parse(text) is not JsonObject root
                || root.Count != 4
                || !root.TryGetPropertyValue("outcome", out var outcomeNode)
                || !root.TryGetPropertyValue("plan", out var planNode)
                || !root.TryGetPropertyValue("open_url", out var urlNode)
                || !root.TryGetPropertyValue("open_kind", out var kindNode))
            {
                return Answer.Reject(BoardSetupCorrections.AnswerInvalid);
            }

            var outcome = outcomeNode is JsonValue o && o.TryGetValue<string>(out var s) ? s : null;
            switch (outcome)
            {
                case BoardSetupRefusals.SignInRequired or BoardSetupRefusals.NoOffers:
                    return planNode is null && urlNode is null && kindNode is null
                        ? new Answer(null, outcome, null, null)
                        : Answer.Reject(BoardSetupCorrections.AnswerInvalid);
                case OpenPageOutcome:
                    var kind = kindNode is JsonValue k && k.TryGetValue<string>(out var kindText) ? kindText : null;
                    if (planNode is not null || kind is not (ListingKind or OfferKind)
                        || urlNode is not JsonValue v || !v.TryGetValue<string>(out var url)
                        || !Uri.TryCreate(url, UriKind.Absolute, out var open))
                    {
                        return Answer.Reject(BoardSetupCorrections.AnswerInvalid);
                    }

                    if ((open.Scheme != Uri.UriSchemeHttp && open.Scheme != Uri.UriSchemeHttps)
                        || open.UserInfo.Length > 0
                        || !string.Equals(open.IdnHost, host, StringComparison.OrdinalIgnoreCase))
                    {
                        return Answer.Reject(BoardSetupCorrections.UrlOffHost);
                    }

                    return new Answer(null, null, open, kind);
                case "plan":
                    if (urlNode is not null || kindNode is not null)
                    {
                        return Answer.Reject(BoardSetupCorrections.AnswerInvalid);
                    }

                    break;
                default:
                    return Answer.Reject(BoardSetupCorrections.AnswerInvalid);
            }

            if (planNode is not JsonObject planObject || !HasExactKeys(planObject))
            {
                return Answer.Reject(BoardSetupCorrections.AnswerInvalid);
            }

            // The host is checked before the plan's own rules, so an off-host URL gets its own reason.
            if ((planObject["listingUrlTemplate"] is JsonValue listingValue && listingValue.TryGetValue<string>(out var listingUrl) && OffHost(listingUrl, host))
                || (planObject["detail"]?["urlTemplate"] is JsonValue templateValue && templateValue.TryGetValue<string>(out var detailUrl) && OffHost(detailUrl, host)))
            {
                return Answer.Reject(BoardSetupCorrections.UrlOffHost);
            }

            ReadPlan plan;
            try
            {
                var withHost = (JsonObject)planObject.DeepClone();
                withHost["boardHost"] = host;
                plan = ReadPlan.FromJson(withHost.ToJsonString());
            }
            catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException or ArgumentException)
            {
                return Answer.Reject(BoardSetupCorrections.PlanInvalid);
            }

            if (!OnHost(plan.ListingUrlTemplate, host) || (plan.Detail?.UrlTemplate is { } template && !OnHost(template, host)))
            {
                return Answer.Reject(BoardSetupCorrections.UrlOffHost);
            }

            var ids = criteria.Criteria.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            if (plan.SearchOptions.Any(option => !ids.Contains(option.CriterionId)))
            {
                return Answer.Reject(BoardSetupCorrections.PlanInvalid);
            }

            return new Answer(plan, null, null, null);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            return Answer.Reject(BoardSetupCorrections.AnswerInvalid);
        }
    }

    /// <summary>Whether a plan object has exactly the schema's keys at every level (every key is required, as in the schema).</summary>
    private static bool HasExactKeys(JsonObject plan)
    {
        static bool Exact(JsonNode? node, params string[] keys) =>
            node is JsonObject obj && obj.Count == keys.Length && keys.All(obj.ContainsKey);

        return Exact(plan, "method", "listingUrlTemplate", "paging", "items", "searchOptions", "detail", "listing", "embeddedJsonSelector")
            && Exact(plan["paging"], "start", "step", "maxPages")
            && (plan["items"] is null || Exact(plan["items"], "itemsPath", "idPath", "urlPath", "titlePath", "contentPath"))
            && plan["searchOptions"] is JsonArray options && options.All(o => Exact(o, "parameter", "value", "criterionId"))
            && (plan["detail"] is null || (Exact(plan["detail"], "urlPath", "urlTemplate", "content") && Exact(plan["detail"]!["content"], "kind", "value")))
            && (plan["listing"] is null || Exact(plan["listing"], "itemSelector", "linkSelector", "titleSelector", "contentSelector", "nextPageSelector"));
    }

    private List<BoardSetupWarning> Warnings(ReadPlan plan, Uri? sample, RobotsTxt robots)
    {
        var token = RobotsTxt.ProductToken(_userAgent);
        var warnings = new List<BoardSetupWarning>();
        var listing = new Uri(plan.ListingUrlTemplate
            .Replace(ReadPlan.PageToken, plan.Paging.Start.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        if (!robots.IsAllowed(token, listing.PathAndQuery))
        {
            warnings.Add(new BoardSetupWarning(BoardSetupWarning.RobotsDisallowsListing));
        }

        Uri? detail = plan.Detail switch
        {
            { UrlTemplate: { } template } => new Uri(template.Replace(ReadPlan.IdToken, "1", StringComparison.Ordinal)),
            not null => sample,
            null => null,
        };
        if (detail is not null && !robots.IsAllowed(token, detail.PathAndQuery))
        {
            warnings.Add(new BoardSetupWarning(BoardSetupWarning.RobotsDisallowsDetail));
        }

        return warnings;
    }

    private static string LoadPrompt()
    {
        const string name = "JobRadar.Core.Ingestion.Prompts.board-setup.md";
        using var stream = typeof(BoardSetupAnalyzer).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LinkTag();

    [GeneratedRegex(@"<a\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AnchorTag();

    [GeneratedRegex(@"\b(?:href|src)\s*=\s*[""'](?<value>[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Reference();

    internal sealed record Page(string Kind, Uri Uri, string Text);

    /// <summary>One answer: a plan, a refusal, a page to open, or only the <see cref="Rejection"/> code of an answer the app can't use.</summary>
    internal sealed record Answer(ReadPlan? Plan, string? Refusal, Uri? OpenUrl, string? OpenKind, string? Rejection = null)
    {
        public static Answer Reject(string code) => new(null, null, null, null, code);
    }

    /// <summary>The previous plan and why it was sent back: its first listing page gave no offers, or its test read found no job offers.</summary>
    internal sealed record Correction(ReadPlan Plan, BoardPlanDiagnostic Reason);

    private sealed class Run(BoardSetupBudget budget)
    {
        public BoardSetupBudget Budget { get; } = budget;

        public int Fetched { get; set; }

        public int Requested { get; set; }

        public int DryReads { get; set; }

        public int Corrections { get; set; }

        public int FromMemory { get; set; }

        public string? LastDryRead { get; set; }

        /// <summary>The latest plan sent back with <see cref="BoardPlanDiagnostics.DetailContentEmpty"/>, with its warnings (#479).</summary>
        public BoardSetupResult? Kept { get; set; }
    }

    /// <summary>
    /// The dry read's fetcher: a page the setup already fetched is served from its raw body at no page; any other page
    /// costs one page of the cap. Disposing it leaves the setup's fetcher open.
    /// </summary>
    private sealed class DryReadFetcher(IPublicSourceFetcher inner, Dictionary<string, string> bodies, Run run) : IPublicSourceFetcher
    {
        public async Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
        {
            if (bodies.TryGetValue(uri.AbsoluteUri, out var body))
            {
                return body;
            }

            if (run.Fetched >= MaxPages)
            {
                throw new PageCapReachedException();
            }

            body = await BoardSetupAnalyzer.FetchAsync(inner, uri, run, cancellationToken).ConfigureAwait(false);
            bodies[uri.AbsoluteUri] = body;
            return body;
        }

        public void Dispose()
        {
        }
    }

    private sealed class CostLimitReachedException : Exception
    {
    }

    private sealed class PageCapReachedException : Exception
    {
    }
}

/// <summary>Registers the board-setup analyzer (#264).</summary>
public static class BoardSetupServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="BoardSetupAnalyzer"/> over the keyed <see cref="LlmSteps.BoardSetup"/> chat client, the shared
    /// <see cref="PublicSourceFetcherFactory"/> and <c>Ingestion:UserAgent</c>. Needs AddJobRadarLlm, AddJobRadarPrompts
    /// and the ingestion registration.
    /// </summary>
    public static IServiceCollection AddJobRadarBoardSetup(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(provider => new BoardSetupAnalyzer(
            provider.GetRequiredKeyedService<IChatClient>(LlmSteps.BoardSetup),
            provider.GetRequiredService<IPromptProvider>(),
            provider.GetRequiredService<IOptions<IngestionOptions>>().Value.UserAgent ?? string.Empty,
            provider.GetRequiredService<PublicSourceFetcherFactory>()));
        return services;
    }
}
