using System.ComponentModel.DataAnnotations;
using System.Globalization;
using JobRadar.Api.Sources;
using JobRadar.Core.Database;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Localization;

namespace JobRadar.Api.Pages;

/// <summary>
/// Owner-only settings and last fetch results for managed sources. A board source picks its filter (#293): a saved
/// filter (<see cref="SourceFilterStore"/>), a new one or none. A new filter is added in two steps: 'Check filter' reads
/// the sentence into criteria without board fields (<see cref="SourceFilterParser.ParseWithoutBoardFieldsAsync"/>) and
/// saves nothing; the confirm posts the checked text and criteria back and saves the filter with the source. On save
/// the source gets its own copy with its board's fields (<see cref="BoardFieldsStep"/>), or without them when that step
/// falls back. RSS rows are legacy: listed, toggled, removed.
/// </summary>
public sealed partial class SourcesModel(
    SchemaReadinessHealthCheck schema, OfferDbContext context, SourceFilterParser parser, BoardFieldsStep boardFields,
    IStringLocalizer<SourcesModel> localizer, IBoardSetupService boardSetup, PendingBoardSetups pendingSetups, BoardBatches batches,
    IConfiguration configuration, IHostEnvironment hostEnvironment, TimeProvider timeProvider, ILogger<SourcesModel> logger) : PageModel
{
    /// <summary>The <see cref="FilterChoice"/> of a new filter typed in the form.</summary>
    public const string NewFilterChoice = "new";

    /// <summary>The <see cref="FilterChoice"/> of a source without a filter.</summary>
    public const string NoFilterChoice = "none";

    private readonly OfferSourceStore _store = new(context);
    private readonly SourceFilterStore _filters = new(context);

    public IReadOnlyList<OfferSource> Sources { get; private set; } = [];

    /// <summary>
    /// For each listed source whose last result is Failed/run_now_timeout and that has raw offers under its current archive
    /// key, by source id: how many of them are read (#431).
    /// </summary>
    public IReadOnlyDictionary<long, OfferReadCounts> TimeoutReadCounts { get; private set; } = new Dictionary<long, OfferReadCounts>();

    /// <summary>The saved filters the form offers, by id, each with the sources that use it.</summary>
    public IReadOnlyList<SourceFilterListing> SavedFilters { get; private set; } = [];

    public const int MaxSettingLength = 2000;

    /// <summary>The request header Scripts/sources-check.js sends to get only the check region back.</summary>
    public const string FragmentHeader = "JobRadar-Fragment";

    /// <summary>The failure reason of a run-now that passed its time limit (RunNowService in the worker).</summary>
    public const string RunNowTimeoutReason = "run_now_timeout";

    /// <summary>How long the script waits for a check before it shows the timed-out message.</summary>
    public const int CheckTimeoutMs = 30_000;

    /// <summary>Whether this Check post asked for the check region alone (<see cref="FragmentHeader"/>: check).</summary>
    public bool CheckFragment { get; private set; }

    /// <summary>The websites a new source can read: only a job board by its address (#364); the form posts it hidden.</summary>
    public static IReadOnlyList<string> Websites { get; } = [OfferSource.BoardKind];

    /// <summary>The board setup shown as a preview, kept server-side under <see cref="PendingSetup"/> until confirm; null otherwise.</summary>
    public PendingBoardSetup? Preview { get; private set; }

    /// <summary>The fixed code of a refused board setup (<see cref="BoardSetupRefusals"/> or <see cref="BoardSetupPageCodes"/>).</summary>
    public string? BoardRefusal { get; private set; }

    /// <summary>A board confirm came with an unknown, expired or mismatched pending setup.</summary>
    public bool SetupExpired { get; private set; }

    public SourceInputError? AddressError { get; private set; }

    /// <summary>The plain message of <see cref="BoardRefusal"/>; a generic one for a code without its own.</summary>
    public string? BoardRefusalMessage => BoardRefusal is not { } code ? null : RefusalMessage(code, BoardRefusalPages, BoardRefusalPlans);

    /// <summary>The pages the refused setup opened (<see cref="BoardSetupOutcome.PagesOpened"/>).</summary>
    public int BoardRefusalPages { get; private set; }

    /// <summary>The plans the refused setup tried (<see cref="BoardSetupOutcome.PlansTried"/>).</summary>
    public int BoardRefusalPlans { get; private set; }

    /// <summary>Whether the editor is set for a job board added by its address.</summary>
    public bool IsBoardKind => string.Equals(Website, OfferSource.BoardKind, StringComparison.Ordinal);

    public bool Saved { get; private set; }
    public bool SavedEnabled { get; private set; }
    public bool SavedRunNow { get; private set; }
    public bool Removed { get; private set; }
    public bool Toggled { get; private set; }

    /// <summary>The localized refusal of a row's 'Run again' post for a disabled source; null otherwise. Not part of <see cref="Rejected"/>.</summary>
    public string? RunNowRefusal { get; private set; }

    /// <summary>The saved source's board step fell back (failed, or changed a criterion): its offers are judged after the fetch.</summary>
    public bool SavedBoardFieldsFailed { get; private set; }

    /// <summary>The criteria of a successful check (or of a still-valid check on a refused save); null otherwise.</summary>
    public SourceCriteria? CheckedCriteria { get; private set; }

    /// <summary>The parts of the filter the model could not use, from the last check.</summary>
    public IReadOnlyList<string> Unusable { get; private set; } = [];

    /// <summary>The check could not be done: no model configured, a failed call or an invalid answer.</summary>
    public bool CheckFailed { get; private set; }

    /// <summary>
    /// Why the monthly source-filter allowance refused this check (<see cref="UsageAllowance.NoApprovalReason"/> or
    /// <see cref="UsageAllowance.AllowanceUsedUpReason"/>): no model call was made; null otherwise.
    /// </summary>
    public string? AllowanceRefusal { get; private set; }

    public OfferSource? Editing { get; private set; }
    public SourceInputError? NameError { get; private set; }
    public SourceInputError? WebsiteError { get; private set; }
    public SourceInputError? FilterError { get; private set; }
    public SourceInputError? RunNowError { get; private set; }
    public SourceInputError? FilterChoiceError { get; private set; }
    public SourceInputError? FilterNameError { get; private set; }
    public bool Rejected => (NameError ?? WebsiteError ?? FilterChoiceError ?? FilterNameError ?? FilterError ?? RunNowError ?? AddressError) is not null;

    /// <summary>How long a run may go without a progress update before its row is flagged as stalled (#370).</summary>
    public static TimeSpan StaleProgressAfter { get; } = TimeSpan.FromMinutes(5);

    /// <summary>Whether some row waits for its requested run or has a run in progress, so the page script refreshes the list (?handler=Board).</summary>
    public bool RunPending => Sources.Any(s => s.RunRequestedAt is not null || s.RunStage is not null);

    /// <summary>The current UTC time the board measures elapsed time and staleness against.</summary>
    public DateTimeOffset Now => timeProvider.GetUtcNow();

    /// <summary>Whether <paramref name="source"/> has a run in progress whose last progress update is older than <see cref="StaleProgressAfter"/>.</summary>
    public bool IsStalled(OfferSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.RunStage is not null && source.ProgressUpdatedAt is { } updated && Now - updated > StaleProgressAfter;
    }

    public sealed record SourceInputError(string Reason, string Message, int Length);

    /// <summary>The id of the batch whose summary panel is shown (?batch=), or null for no panel.</summary>
    public string? BatchId { get; private set; }

    /// <summary>The shown batch as it is now; null with <see cref="BatchId"/> set when it is unknown or expired.</summary>
    public BoardBatchSnapshot? Batch { get; private set; }

    /// <summary>Why the batch form's address list was refused (blank_addresses, too_many_addresses); null otherwise.</summary>
    public SourceInputError? BatchAddressesError { get; private set; }

    /// <summary>Why the batch form's filter choice was refused (unknown_filter); null otherwise.</summary>
    public SourceInputError? BatchFilterChoiceError { get; private set; }

    /// <summary>The batch form's filter choice: a saved filter's id, <see cref="NewFilterChoice"/> or <see cref="NoFilterChoice"/>. Kept apart from the editor's.</summary>
    public string BatchFilterChoice { get; private set; } = NoFilterChoice;

    /// <summary>A Batch post was refused: the batch form shows its errors and goes first; nothing was started.</summary>
    public bool BatchRejected => (BatchAddressesError ?? BatchFilterChoiceError ?? BatchFilterError ?? BatchFilterNameError) is not null;

    /// <summary>Why the batch's new filter sentence was refused (empty_sentence, unchecked_filter, filter_changed, …); null otherwise.</summary>
    public SourceInputError? BatchFilterError { get; private set; }

    /// <summary>Why the batch's new filter name was refused (blank_filter_name, filter_name_too_long); null otherwise.</summary>
    public SourceInputError? BatchFilterNameError { get; private set; }

    /// <summary>The criteria of the batch's checked new filter, carried in the batch form's hidden fields; null otherwise.</summary>
    public SourceCriteria? BatchCheckedCriteria { get; private set; }

    /// <summary>The sentence <see cref="BatchCheckedCriteria"/> was read from.</summary>
    public string? BatchCheckedFilter { get; private set; }

    /// <summary>The parts of the batch's new filter the model could not use, from its check.</summary>
    public IReadOnlyList<string> BatchUnusable { get; private set; } = [];

    /// <summary>The batch check could not be done: no model configured, a failed call or an invalid answer.</summary>
    public bool BatchCheckFailed { get; private set; }

    /// <summary>Why the monthly allowance refused the batch check (no model call was made); null otherwise.</summary>
    public string? BatchAllowanceRefusal { get; private set; }

    /// <summary>How many addresses the batch form holds, at most <see cref="BoardBatchParser.MaxAddresses"/>: one tick each in the filter's fan.</summary>
    public int BatchAddressCount { get; private set; }

    /// <summary>The name an unnamed batch filter is saved under.</summary>
    public string BatchDefaultFilterName => localizer["BatchDefaultFilterName"];

    /// <summary>The batch form goes first: it was refused, or its new filter was just checked.</summary>
    public bool BatchFirst => BatchRejected || BatchCheckedCriteria is not null || BatchCheckFailed || BatchAllowanceRefusal is not null;

    /// <summary>The batch form's new filter sentence.</summary>
    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? BatchFilter { get; set; }

    /// <summary>The name the batch's new filter is saved under; empty takes <see cref="BatchDefaultFilterName"/>.</summary>
    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? BatchFilterName { get; set; }

    /// <summary>The pasted addresses of the batch form, one per line.</summary>
    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? BatchAddresses { get; set; }

    /// <summary>Whether the batch's added rows are saved enabled (the form's checkbox; on by default).</summary>
    [BindProperty]
    public bool BatchEnabled { get; set; }

    /// <summary>
    /// The plain message of a board setup refusal code, a generic one for a code without its own, saying what the setup
    /// tried: the pages it opened and, for the codes that come after a plan was tried, its reading attempts. A 0 is left out.
    /// </summary>
    public string RefusalMessage(string? code, int pagesOpened = 0, int plansTried = 0)
    {
        var template = code is not null && localizer["Refusal_" + code] is { ResourceNotFound: false } message ? message.Value : localizer["RefusalUnknown"].Value;
        var counts = new List<string>();
        if (pagesOpened > 0)
        {
            counts.Add(string.Format(CultureInfo.CurrentCulture, localizer["RefusalPagesOpened"].Value, pagesOpened));
        }

        if (plansTried > 0 && code is BoardSetupRefusals.PlanMatchedNothing or BoardSetupRefusals.NotJobOffers or BoardSetupRefusals.CostLimit)
        {
            counts.Add(string.Format(CultureInfo.CurrentCulture, localizer["RefusalReadingAttempts"].Value, plansTried));
        }

        var tried = counts.Count == 0 ? string.Empty : " (" + string.Join(", ", counts) + ")";
        return string.Format(CultureInfo.CurrentCulture, template, tried);
    }

    [BindProperty]
    public long? Id { get; set; }

    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Name { get; set; }

    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Website { get; set; }

    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Filter { get; set; }

    /// <summary>The filter text the posted criteria were checked for.</summary>
    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? CheckedFilter { get; set; }

    /// <summary>The checked criteria as JSON, carried by the form between the check and the confirm.</summary>
    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Criteria { get; set; }

    /// <summary>The job board's address (Board kind only).</summary>
    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Address { get; set; }

    /// <summary>The id of the pending board setup the preview was made from; the form carries nothing else of it.</summary>
    [BindProperty]
    public string? PendingSetup { get; set; }

    /// <summary>The filter choice: a saved filter's id, <see cref="NewFilterChoice"/> or <see cref="NoFilterChoice"/>.</summary>
    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? FilterChoice { get; set; }

    /// <summary>The name a new filter is saved under; proposed from the source's name.</summary>
    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? FilterName { get; set; }

    [BindProperty]
    public bool Enabled { get; set; }

    [BindProperty]
    public bool RunNow { get; set; }

    public async Task<IActionResult> OnGetAsync(long? edit, string? batch, CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        ResetEditor();
        if (!ModelState.IsValid)
        {
            return NotFound();
        }

        ShowBatch(batch);

        if (edit is { } id)
        {
            if (await _store.FindAsync(id, cancellationToken) is not { } source || OfferSource.IsLegacyKind(source.Kind))
            {
                return NotFound();
            }

            Editing = source;
            Name = source.DisplayName;
            Website = source.Kind;
            Filter = source.Filter;
            Address = source.Kind == OfferSource.BoardKind ? source.Url : null;
            Enabled = source.Enabled;
            FilterChoice = source.FilterId is { } filterId ? filterId.ToString(CultureInfo.InvariantCulture)
                : source.Filter is not null ? NewFilterChoice : NoFilterChoice;
            FilterName = FilterChoice == NewFilterChoice ? source.DisplayName : null;
        }

        return await BoardAsync(cancellationToken);
    }

    /// <summary>Only the source list (_SourcesBoard), for the page script to swap in while a run is pending.</summary>
    public async Task<IActionResult> OnGetBoardAsync(long? edit, CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return NotFound();
        }

        Sources = await _store.ListAsync(cancellationToken);
        TimeoutReadCounts = await LoadTimeoutReadCountsAsync(cancellationToken);
        Editing = edit is { } id ? Sources.FirstOrDefault(s => s.Id == id && !OfferSource.IsLegacyKind(s.Kind)) : null;
        return Partial("_SourcesBoard", this);
    }

    /// <summary>Only the batch summary panel (_SourcesBatchStatus), for the page script to swap in until the batch is finished.</summary>
    public async Task<IActionResult> OnGetBatchStatusAsync(string? batch, CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        ShowBatch(batch ?? string.Empty);
        return Partial("_SourcesBatchStatus", this);
    }

    /// <summary>
    /// 'Add several boards': resolves the filter choice once (a saved filter's stored criteria, a new filter checked
    /// before by <see cref="OnPostBatchCheckAsync"/>, or none), checks the list, saves a new filter as one
    /// <c>source_filters</c> row, starts a batch (<see cref="BoardBatches.Start"/>) and redirects to its summary. A
    /// refusal writes and starts nothing.
    /// </summary>
    public async Task<IActionResult> OnPostBatchAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        var posted = FilterChoice;
        var enabled = BatchEnabled;
        var checkedFilter = CheckedFilter;
        var checkedCriteria = Criteria;
        ResetEditor();
        BatchEnabled = enabled;
        FilterChoice = posted;
        var choice = ResolveChoice(string.Empty);
        BatchFilterChoice = FilterChoice ?? NoFilterChoice;
        var unknownFilter = FilterChoiceError is not null;
        FilterChoiceError = null;
        FilterChoice = NewFilterChoice;
        SourceFilterListing? picked = null;
        if (!unknownFilter && choice is { } savedFilterId)
        {
            picked = await _filters.FindAsync(savedFilterId, cancellationToken);
            unknownFilter = picked is null;
        }

        var sentence = BatchFilter ?? string.Empty;
        SourceCriteria? confirmed = null;
        string? newFilterName = null;
        if (!unknownFilter && BatchFilterChoice == NewFilterChoice)
        {
            newFilterName = ValidateBatchFilterName();
            BatchFilterError = SentenceError(sentence) ?? ConfirmedCriteria(sentence, checkedFilter, checkedCriteria, out confirmed);
            if (confirmed is not null)
            {
                // Still the checked sentence: the form keeps the reading if something else is refused.
                (BatchCheckedFilter, BatchCheckedCriteria) = (sentence, confirmed);
            }
        }

        BatchFilterChoiceError = unknownFilter ? new("unknown_filter", localizer["UnknownFilter"], 0) : null;
        var count = CountAddresses(BatchAddresses);
        BatchAddressCount = Math.Min(count, BoardBatchParser.MaxAddresses);
        BatchAddressesError = count == 0 ? new("blank_addresses", localizer["BlankAddresses"], 0)
            : count > BoardBatchParser.MaxAddresses
                ? new("too_many_addresses", localizer["TooManyAddresses", Number(count), Number(BoardBatchParser.MaxAddresses), Number(count - BoardBatchParser.MaxAddresses)], count)
                : null;
        if ((BatchFilterChoiceError ?? BatchFilterError ?? BatchFilterNameError ?? BatchAddressesError) is { } error)
        {
            LogBatchRejected(logger, error.Reason, count);
            BatchFilterChoice = unknownFilter ? string.Empty : BatchFilterChoice;
            BatchFilter = BatchFilterError is { Reason: "filter_too_long" or "blank_filter" } ? null : BatchFilter;
            BatchFilterName = BatchFilterNameError is null ? BatchFilterName : null;
            return await BoardAsync(cancellationToken);
        }

        BoardBatchFilter filter;
        if (picked is not null)
        {
            filter = new BoardBatchFilter(picked.Filter.Sentence, SourceCriteria.FromJson(picked.Filter.Criteria), picked.Filter.Id, enabled);
        }
        else if (confirmed is not null && newFilterName is not null)
        {
            // One shared row: every source the batch adds uses its id and its stored (canonical) criteria.
            var saved = await _filters.AddAsync(newFilterName, sentence, confirmed.ToJson(), cancellationToken);
            filter = new BoardBatchFilter(saved.Sentence, SourceCriteria.FromJson(saved.Criteria), saved.Id, enabled);
        }
        else
        {
            filter = BoardBatchFilter.None with { Enabled = enabled };
        }

        var start = batches.Start(BatchAddresses, filter);
        if (start.Id is not { } id)
        {
            var reason = start.RefusalCode ?? BoardBatchParser.NoAddresses;
            LogBatchRejected(logger, reason, count);
            BatchAddressesError = new(reason, localizer["BlankAddresses"], 0);
            return await BoardAsync(cancellationToken);
        }

        LogBatchStarted(logger, id, count, filter.Criteria.Criteria.Count, filter.FilterId is not null, enabled);
        return Redirect("/sources?batch=" + Uri.EscapeDataString(id));
    }

    /// <summary>
    /// The batch form's 'Check filter' for a new filter: takes one source-filter use and reads the sentence once into
    /// criteria without board fields, in the stored language (Polish by default). Saves nothing and starts nothing; the
    /// form carries the checked sentence and criteria to the submit.
    /// </summary>
    public async Task<IActionResult> OnPostBatchCheckAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        var enabled = BatchEnabled;
        ResetEditor();
        BatchEnabled = enabled;
        BatchFilterChoice = NewFilterChoice;
        BatchAddressCount = Math.Min(CountAddresses(BatchAddresses), BoardBatchParser.MaxAddresses);
        var sentence = BatchFilter ?? string.Empty;
        ValidateBatchFilterName();
        BatchFilterError = SentenceError(sentence);
        if ((BatchFilterError ?? BatchFilterNameError) is { } error)
        {
            LogCheckRejected(logger, error.Reason, 0, 0, sentence.Length);
            BatchFilter = BatchFilterError is { Reason: "filter_too_long" or "blank_filter" } ? null : BatchFilter;
            BatchFilterName = BatchFilterNameError is null ? BatchFilterName : null;
            return await BoardAsync(cancellationToken);
        }

        var refused = await TakeUseAsync(string.Empty, sentence, cancellationToken);
        (BatchAllowanceRefusal, AllowanceRefusal) = (AllowanceRefusal, null);
        if (refused)
        {
            return await BoardAsync(cancellationToken);
        }

        var language = await new AppSettingsStore(context).GetLanguageAsync(cancellationToken) ?? AppLanguage.Pl;
        var result = await parser.ParseWithoutBoardFieldsAsync(sentence, language, cancellationToken);
        if (!result.Succeeded || result.Criteria is not { } read)
        {
            LogCheckFailed(logger, result.FailureReason ?? SourceFilterFailures.AnswerInvalid, 0, sentence.Length);
            BatchCheckFailed = true;
            return await BoardAsync(cancellationToken);
        }

        (BatchCheckedFilter, BatchCheckedCriteria, BatchUnusable) = (sentence, read, result.Unusable);
        LogChecked(logger, 0, sentence.Length, read.Criteria.Count, result.Unusable.Count);
        return await BoardAsync(cancellationToken);
    }

    /// <summary>Why a new filter's sentence can't be checked or saved: empty, blank or too long; null when it can.</summary>
    private SourceInputError? SentenceError(string sentence) =>
        sentence.Length == 0 ? new("empty_sentence", localizer["EmptySentence"], 0)
            : sentence.Length > MaxSettingLength ? new("filter_too_long", localizer["FilterTooLong", Number(MaxSettingLength)], sentence.Length)
            : string.IsNullOrWhiteSpace(sentence) ? new("blank_filter", localizer["BlankFilter"], sentence.Length) : null;

    /// <summary>
    /// The name the batch's new filter is saved under: an empty field takes <see cref="BatchDefaultFilterName"/>; only a
    /// typed blank or too long name is refused (<see cref="BatchFilterNameError"/>).
    /// </summary>
    private string ValidateBatchFilterName()
    {
        BatchFilterNameError = NewFilterNameError(BatchFilterName);
        return string.IsNullOrEmpty(BatchFilterName) ? BatchDefaultFilterName : BatchFilterName;
    }

    /// <summary>The number of distinct non-blank trimmed lines, as <see cref="BoardBatchParser"/> counts them.</summary>
    private static int CountAddresses(string? pasted) =>
        (pasted ?? string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal).Count();

    /// <summary>Shows the summary panel of batch <paramref name="id"/>; an unknown or expired id shows 'no longer available'.</summary>
    private void ShowBatch(string? id)
    {
        if (id is null)
        {
            return;
        }

        BatchId = id;
        Batch = batches.Find(id);
    }

    public async Task<IActionResult> OnPostCheckAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        if (!await FindEditingAsync(cancellationToken))
        {
            return NotFound();
        }

        CheckFragment = string.Equals(Request.Headers[FragmentHeader], "check", StringComparison.Ordinal);
        var name = Name ?? string.Empty;
        var filter = Filter ?? string.Empty;
        var website = CanonicalWebsite(Website);
        Validate(name, website, filter);
        CheckedFilter = null;
        Criteria = null;
        if (website == OfferSource.BoardKind)
        {
            // A board is set up with the chosen filter: a saved one, a new one or none.
            return await CheckBoardAsync(name, filter, cancellationToken);
        }

        // Only a job board by its address can be added (#364): any other website is refused before any model call.
        var refused = RejectedError() ?? new("unknown_website", localizer["UnknownWebsite"], (Website ?? string.Empty).Length);
        LogCheckRejected(logger, refused.Reason, name.Length, (Website ?? string.Empty).Length, filter.Length);
        return CheckFragment ? Partial("_SourceCheck", this) : await RefusedAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        if (!await FindEditingAsync(cancellationToken))
        {
            return NotFound();
        }

        var name = Name ?? string.Empty;
        var filter = Filter ?? string.Empty;
        var website = CanonicalWebsite(Website);
        if (website == OfferSource.BoardKind)
        {
            // A board is saved only from its pending setup, never through the website URL choice below.
            return await ConfirmBoardAsync(name, cancellationToken);
        }

        // Only a job board by its address can be saved (#364): any other website is refused and nothing is stored.
        Validate(name, website, filter);
        var refused = RejectedError() ?? new("unknown_website", localizer["UnknownWebsite"], (Website ?? string.Empty).Length);
        LogRejected(logger, refused.Reason, name.Length, (Website ?? string.Empty).Length, filter.Length);
        CheckedFilter = null;
        Criteria = null;
        return await RefusedAsync(cancellationToken);
    }

    /// <summary>The Board check: address, filter, setup and test read; the result is kept server-side and previewed.</summary>
    private async Task<IActionResult> CheckBoardAsync(string name, string filter, CancellationToken cancellationToken)
    {
        var address = (Address ?? string.Empty).Trim();
        AddressError = address.Length == 0 ? new("blank_address", localizer["BlankAddress"], address.Length)
            : address.Length > MaxSettingLength ? new("address_too_long", localizer["AddressTooLong", Number(MaxSettingLength)], address.Length)
            : !Uri.TryCreate(address, UriKind.Absolute, out var parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
                ? new("address_not_http", localizer["AddressNotHttp"], address.Length) : null;
        var choice = ResolveChoice(filter);
        SourceFilterListing? picked = null;
        string? newFilterName = null;
        if (choice is { } savedFilterId)
        {
            // A saved filter: its own sentence and criteria; the textarea is not used and no model is called.
            FilterError = null;
            picked = await _filters.FindAsync(savedFilterId, cancellationToken);
            FilterChoiceError = picked is null ? new("unknown_filter", localizer["UnknownFilter"], 0) : null;
        }
        else if (FilterChoice == NewFilterChoice)
        {
            newFilterName = ValidateNewFilterName(name);
            FilterError ??= filter.Length == 0 ? new("empty_sentence", localizer["EmptySentence"], 0) : null;
        }
        else
        {
            FilterError = null;
        }

        if ((AddressError ?? RejectedError()) is { } error)
        {
            LogCheckRejected(logger, error.Reason, name.Length, (Website ?? string.Empty).Length, filter.Length);
            Address = AddressError is { Reason: "address_too_long" } ? null : Address;
            return await RefusedAsync(cancellationToken);
        }

        var uri = new Uri(address, UriKind.Absolute);
        SourceCriteria criteria;
        if (picked is not null)
        {
            criteria = SourceCriteria.FromJson(picked.Filter.Criteria);
            filter = picked.Filter.Sentence;
        }
        else if (newFilterName is null)
        {
            criteria = new SourceCriteria([]);
            filter = string.Empty;
        }
        else
        {
            if (await TakeUseAsync(name, filter, cancellationToken))
            {
                return await BoardAsync(cancellationToken);
            }

            var language = await new AppSettingsStore(context).GetLanguageAsync(cancellationToken) ?? AppLanguage.Pl;
            var result = await parser.ParseWithoutBoardFieldsAsync(filter, language, cancellationToken);
            if (!result.Succeeded || result.Criteria is not { } read)
            {
                LogCheckFailed(logger, result.FailureReason ?? SourceFilterFailures.AnswerInvalid, name.Length, filter.Length);
                CheckFailed = true;
                return await BoardAsync(cancellationToken);
            }

            criteria = read;
            Unusable = result.Unusable;
        }

        var outcome = await boardSetup.SetUpAsync(uri, criteria, cancellationToken);
        if (outcome.TestRead is not { VerifiedPlan: { } verifiedPlan } testRead)
        {
            BoardRefusal = outcome.RefusalCode ?? BoardSetupRefusals.SetupFailed;
            (BoardRefusalPages, BoardRefusalPlans) = (outcome.PagesOpened, outcome.PlansTried);
            LogBoardRefused(logger, BoardRefusal, address.Length, filter.Length);
            return await BoardAsync(cancellationToken);
        }

        Preview = new PendingBoardSetup(
            Editing?.Id, address, filter, criteria, verifiedPlan, testRead.Samples, testRead.AppliedCriteria, testRead.JudgedAfterReading, outcome.Warnings)
        {
            FieldChecks = testRead.FieldChecks,
            OfferPages = testRead.OfferPages,
            FilterId = picked?.Filter.Id,
            NewFilterName = newFilterName,
        };
        PendingSetup = pendingSetups.Add(Preview);
        Address = address;
        LogBoardChecked(logger, address.Length, filter.Length, criteria.Criteria.Count, testRead.Samples.Count, testRead.AppliedCriteria.Count, outcome.Warnings.Count);
        return await BoardAsync(cancellationToken);
    }

    /// <summary>The Board confirm: saves the address, filter, criteria and verified plan of the pending setup, then drops it.</summary>
    private async Task<IActionResult> ConfirmBoardAsync(string name, CancellationToken cancellationToken)
    {
        if (WebsiteError is { } legacy)
        {
            // An older row is never saved through the form, whatever the pending setup says.
            LogRejected(logger, legacy.Reason, name.Length, (Website ?? string.Empty).Length, (Filter ?? string.Empty).Length);
            PendingSetup = null;
            return await RefusedAsync(cancellationToken);
        }

        var pending = pendingSetups.Find(PendingSetup);
        if (pending is null || pending.SourceId != Id || PendingSetup is not { } pendingId)
        {
            SetupExpired = true;
            PendingSetup = null;
            LogRejected(logger, BoardSetupPageCodes.SetupExpired, name.Length, (Website ?? string.Empty).Length, (Filter ?? string.Empty).Length);
            return await BoardAsync(cancellationToken);
        }

        Validate(name, OfferSource.BoardKind, pending.Filter);
        if (pending.FilterId is { } pickedId && await _filters.FindAsync(pickedId, cancellationToken) is null)
        {
            // The saved filter was removed after the check: nothing is saved.
            FilterChoiceError = new("unknown_filter", localizer["UnknownFilter"], 0);
        }

        RunNowError = RunNow && !Enabled ? new("run_now_disabled", localizer["RunNowDisabled"], 0) : null;
        if (RejectedError() is { } error)
        {
            LogRejected(logger, error.Reason, name.Length, (Website ?? string.Empty).Length, pending.Filter.Length);
            Preview = pending;
            Address = pending.Address;
            Filter = pending.Filter;
            Name = NameError is null ? Name : null;
            return await BoardAsync(cancellationToken);
        }

        var savedFilter = pending.Filter.Length == 0 ? null : pending.Filter;
        var savedCriteria = savedFilter is null ? null : pending.Criteria.ToJson();
        var plan = pending.Plan.ToJson();
        long savedId;
        long? filterId = pending.FilterId;
        await using (var transaction = await context.Database.BeginTransactionAsync(cancellationToken))
        {
            if (pending.NewFilterName is { } newFilterName && savedCriteria is not null)
            {
                filterId = (await _filters.AddAsync(newFilterName, pending.Filter, savedCriteria, cancellationToken)).Id;
            }

            if (Id is { } id)
            {
                if (!await _store.EditAsync(id, name, OfferSource.BoardKind, pending.Address, savedFilter, savedCriteria, plan, filterId, Enabled, cancellationToken))
                {
                    return NotFound();
                }

                savedId = id;
            }
            else
            {
                savedId = (await _store.AddAsync(name, OfferSource.BoardKind, pending.Address, savedFilter, savedCriteria, plan, filterId, Enabled, cancellationToken)).Id;
            }

            await transaction.CommitAsync(cancellationToken);
        }

        pendingSetups.Remove(pendingId);
        if (RunNow)
        {
            await _store.RequestRunAsync(savedId, cancellationToken);
        }

        LogSaved(logger, savedId, OfferSource.BoardKind, name.Length, pending.Filter.Length, pending.Criteria.Criteria.Count, RunNow);
        Saved = true;
        SavedEnabled = Enabled;
        SavedRunNow = RunNow;
        ResetEditor();
        return await BoardAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostToggleAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (Id is not { } id || await _store.FindAsync(id, cancellationToken) is not { Kind: OfferSource.RssKind } source)
        {
            return NotFound();
        }

        if (!await _store.EditAsync(id, source.DisplayName, source.Kind, source.Url, source.Filter, !source.Enabled, cancellationToken))
        {
            return NotFound();
        }

        LogToggled(logger, id, !source.Enabled);
        Toggled = true;
        ResetEditor();
        return await BoardAsync(cancellationToken);
    }

    /// <summary>A row's 'Run again': asks the worker's run-now poll for the source, unless it is disabled or already requested.</summary>
    public async Task<IActionResult> OnPostRunNowAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (Id is not { } id || await _store.FindAsync(id, cancellationToken) is not { } source)
        {
            return NotFound();
        }

        if (!source.Enabled)
        {
            LogRunNowRefused(logger, id, "source_disabled");
            RunNowRefusal = localizer["RunNowSourceDisabled"];
        }
        else if (source.RunRequestedAt is null)
        {
            if (!await _store.RequestRunAsync(id, cancellationToken))
            {
                return NotFound();
            }

            LogRunRequested(logger, id);
        }

        ResetEditor();
        return await BoardAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostCancelRunAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        // Clears the pending request and the active stage: a stale stage of a crashed worker goes, and a run-now in
        // progress sees its request gone at its next cancel check.
        if (Id is not { } id || !await _store.ResetRunAsync(id, cancellationToken))
        {
            return NotFound();
        }

        LogRunCancelled(logger, id);
        ResetEditor();
        return await BoardAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (Id is not { } id || !await _store.RemoveAsync(id, cancellationToken))
        {
            return NotFound();
        }

        LogRemoved(logger, id);
        Removed = true;
        ResetEditor();
        return await BoardAsync(cancellationToken);
    }

    /// <summary>
    /// The refusal of criteria posted from a check (<paramref name="checkedFilter"/>, <paramref name="criteria"/>) that is
    /// not a check of exactly <paramref name="filter"/>: unchecked_filter, filter_changed or invalid_criteria; null with
    /// <paramref name="confirmed"/> set (canonical, without board fields) when it is.
    /// </summary>
    private SourceInputError? ConfirmedCriteria(string filter, string? checkedFilter, string? criteria, out SourceCriteria? confirmed)
    {
        confirmed = null;
        string message = localizer["UncheckedFilter"];
        if (string.IsNullOrEmpty(criteria))
        {
            return new("unchecked_filter", message, filter.Length);
        }

        if (!string.Equals(checkedFilter, filter, StringComparison.Ordinal))
        {
            return new("filter_changed", localizer["FilterChanged"], filter.Length);
        }

        try
        {
            confirmed = SourceCriteria.FromJson(SourceFilter.CanonicalCriteria(criteria));
            return null;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return new("invalid_criteria", message, filter.Length);
        }
    }

    /// <summary>
    /// The posted saved filter's id, or null for a new filter or none (<see cref="FilterChoice"/> is set to which). A post
    /// without a choice is a new filter when it has a sentence and none otherwise; an unparsable choice is refused.
    /// </summary>
    private long? ResolveChoice(string filter)
    {
        if (string.IsNullOrEmpty(FilterChoice))
        {
            FilterChoice = filter.Length > 0 ? NewFilterChoice : NoFilterChoice;
        }

        if (FilterChoice is NewFilterChoice or NoFilterChoice)
        {
            return null;
        }

        if (long.TryParse(FilterChoice, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return id;
        }

        FilterChoiceError = new("unknown_filter", localizer["UnknownFilter"], 0);
        return null;
    }

    /// <summary>
    /// The source's copy of <paramref name="confirmed"/> with its board's fields, and the fallback code when the step
    /// failed or changed a criterion (then the copy is the confirmed criteria without board fields). No board fields
    /// for the kind, or no criteria, is not a fallback.
    /// </summary>
    private async Task<(string Criteria, string? Fallback)> WithBoardFieldsAsync(SourceCriteria confirmed, string kind, CancellationToken cancellationToken)
    {
        var result = await boardFields.AddAsync(confirmed, kind, cancellationToken);
        var withoutFields = new SourceCriteria(result.Criteria.Criteria.Select(c => new SourceCriterion(c.Id, c.Kind, c.Description, c.Salary)));
        if (!withoutFields.Equals(confirmed))
        {
            return (confirmed.ToJson(), MismatchFallback);
        }

        return result.FallbackReason is null or BoardFieldsFallbacks.NoBoardFields or BoardFieldsFallbacks.NoCriteria
            ? (result.Criteria.ToJson(), null)
            : (confirmed.ToJson(), result.FallbackReason);
    }

    /// <summary>The fallback code of a board step whose criteria differ from the confirmed ones.</summary>
    private const string MismatchFallback = "criteria_changed";

    private async Task<bool> FindEditingAsync(CancellationToken cancellationToken)
    {
        if (Id is not { } sourceId)
        {
            return true;
        }

        Editing = await _store.FindAsync(sourceId, cancellationToken);
        if (Editing is not null && OfferSource.IsLegacyKind(Editing.Kind))
        {
            // An older row (RSS, justjoin.it, No Fluff Jobs) is never edited through the form.
            WebsiteError = new("legacy_source", localizer["LegacySource"], 0);
        }

        return Editing is not null;
    }

    /// <summary>
    /// Takes one source-filter use before the check's model call. True when the allowance refused it: then
    /// <see cref="AllowanceRefusal"/> is set, the refusal is logged and no call may be made.
    /// </summary>
    private async Task<bool> TakeUseAsync(string name, string filter, CancellationToken cancellationToken)
    {
        var environment = CostApprovals.EnvironmentOf(configuration, hostEnvironment.EnvironmentName);
        if (await UsageAllowance.TryTakeAsync(
                context, UsageKinds.SourceFilter, environment, timeProvider.GetUtcNow(), CostApprovals.FindSourceFilterAllowanceAsync, cancellationToken) is not { } refusal)
        {
            return false;
        }

        AllowanceRefusal = refusal;
        LogCheckRefused(logger, refusal, name.Length, filter.Length);
        return true;
    }

    /// <summary>
    /// The name a new filter is saved under: an empty name field takes the proposed name, the source's name; only a typed
    /// blank or too long name is refused (<see cref="FilterNameError"/>).
    /// </summary>
    private string ValidateNewFilterName(string name)
    {
        FilterNameError = NewFilterNameError(FilterName);
        return string.IsNullOrEmpty(FilterName) ? name : FilterName;
    }

    /// <summary>Why a typed new filter name is refused: blank or too long; null for an empty (proposed) or valid one.</summary>
    private SourceInputError? NewFilterNameError(string? typed) =>
        string.IsNullOrEmpty(typed) ? null
            : string.IsNullOrWhiteSpace(typed) ? new("blank_filter_name", localizer["BlankFilterName"], typed.Length)
            : typed.Length > SourceFilter.MaxNameLength ? new("filter_name_too_long", localizer["FilterNameTooLong", Number(SourceFilter.MaxNameLength)], typed.Length)
            : null;

    private static string? CanonicalWebsite(string? website) =>
        Websites.FirstOrDefault(w => string.Equals(w, website, StringComparison.OrdinalIgnoreCase));

    private void Validate(string name, string? website, string filter)
    {
        NameError = string.IsNullOrWhiteSpace(name) ? new("blank_name", localizer["BlankName"], name.Length)
            : name.Length > OfferSource.MaxDisplayNameLength ? new("name_too_long", localizer["NameTooLong", Number(OfferSource.MaxDisplayNameLength)], name.Length) : null;
        WebsiteError ??= website is null ? new("unknown_website", localizer["UnknownWebsite"], (Website ?? string.Empty).Length) : null;
        FilterError = filter.Length > MaxSettingLength ? new("filter_too_long", localizer["FilterTooLong", Number(MaxSettingLength)], filter.Length)
            : filter.Length > 0 && string.IsNullOrWhiteSpace(filter) ? new("blank_filter", localizer["BlankFilter"], filter.Length) : null;
    }

    private static string Number(int value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private SourceInputError? RejectedError() => WebsiteError ?? NameError ?? FilterChoiceError ?? FilterNameError ?? FilterError ?? RunNowError;

    /// <summary>A refused check or save: keeps what was typed, except a value that is itself the refused one.</summary>
    private async Task<PageResult> RefusedAsync(CancellationToken cancellationToken)
    {
        Name = NameError is null ? Name : null;
        Website = OfferSource.BoardKind;
        Filter = FilterError is { Reason: "filter_too_long" or "blank_filter" } ? null : Filter;
        FilterName = FilterNameError is null ? FilterName ?? (FilterChoice == NewFilterChoice ? Name : null) : null;
        FilterChoice = FilterChoiceError is null ? FilterChoice : NewFilterChoice;
        return await BoardAsync(cancellationToken);
    }

    private void ResetEditor()
    {
        Editing = null;
        Name = null;
        Website = OfferSource.BoardKind;
        Filter = null;
        Address = null;
        PendingSetup = null;
        Preview = null;
        CheckedFilter = null;
        Criteria = null;
        CheckedCriteria = null;
        Unusable = [];
        Enabled = true;
        RunNow = false;
        FilterChoice = NewFilterChoice;
        FilterName = null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "source check rejected: {Reason}, name length {NameLength}, website length {WebsiteLength}, filter length {FilterLength}")]
    private static partial void LogCheckRejected(ILogger logger, string reason, int nameLength, int websiteLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "source filter checked: name length {NameLength}, filter length {FilterLength}, criteria {CriteriaCount}, unusable parts {UnusableCount}")]
    private static partial void LogChecked(ILogger logger, int nameLength, int filterLength, int criteriaCount, int unusableCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "source filter check failed: {Reason}, name length {NameLength}, filter length {FilterLength}")]
    private static partial void LogCheckFailed(ILogger logger, string reason, int nameLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "source filter check refused by the monthly allowance: {Reason}, name length {NameLength}, filter length {FilterLength}")]
    private static partial void LogCheckRefused(ILogger logger, string reason, int nameLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "source save rejected: {Reason}, name length {NameLength}, website length {WebsiteLength}, filter length {FilterLength}")]
    private static partial void LogRejected(ILogger logger, string reason, int nameLength, int websiteLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "source saved: id {Id}, kind {Kind}, name length {NameLength}, filter length {FilterLength}, criteria {CriteriaCount}, run now {RunNow}")]
    private static partial void LogSaved(ILogger logger, long id, string kind, int nameLength, int filterLength, int criteriaCount, bool runNow);

    [LoggerMessage(Level = LogLevel.Information, Message = "board setup refused: {Code}, address length {AddressLength}, filter length {FilterLength}")]
    private static partial void LogBoardRefused(ILogger logger, string code, int addressLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "board set up: address length {AddressLength}, filter length {FilterLength}, criteria {CriteriaCount}, samples {SampleCount}, applied {AppliedCount}, warnings {WarningCount}")]
    private static partial void LogBoardChecked(ILogger logger, int addressLength, int filterLength, int criteriaCount, int sampleCount, int appliedCount, int warningCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "source board fields fell back: id {Id}, {Reason}")]
    private static partial void LogBoardFieldsFellBack(ILogger logger, long id, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "source toggled: id {Id}, enabled {Enabled}")]
    private static partial void LogToggled(ILogger logger, long id, bool enabled);

    [LoggerMessage(Level = LogLevel.Information, Message = "source run requested: id {Id}")]
    private static partial void LogRunRequested(ILogger logger, long id);

    [LoggerMessage(Level = LogLevel.Information, Message = "source run cancelled or reset: id {Id}")]
    private static partial void LogRunCancelled(ILogger logger, long id);

    [LoggerMessage(Level = LogLevel.Information, Message = "source run request refused: id {Id}, {Reason}")]
    private static partial void LogRunNowRefused(ILogger logger, long id, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "source batch started: batch {BatchId}, addresses {AddressCount}, criteria {CriteriaCount}, saved filter {SavedFilter}, enabled {Enabled}")]
    private static partial void LogBatchStarted(ILogger logger, string batchId, int addressCount, int criteriaCount, bool savedFilter, bool enabled);

    [LoggerMessage(Level = LogLevel.Information, Message = "source batch rejected: {Reason}, addresses {AddressCount}")]
    private static partial void LogBatchRejected(ILogger logger, string reason, int addressCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "source removed: id {Id}")]
    private static partial void LogRemoved(ILogger logger, long id);

    private async Task<bool> IsReadyAsync(CancellationToken cancellationToken) =>
        (await schema.CheckHealthAsync(new HealthCheckContext(), cancellationToken)).Status == HealthStatus.Healthy;

    /// <summary>The check region alone for a scripted check, otherwise the full page.</summary>
    private async Task<IActionResult> CheckResultAsync(CancellationToken cancellationToken) =>
        CheckFragment ? Partial("_SourceCheck", this) : await BoardAsync(cancellationToken);

    private async Task<PageResult> BoardAsync(CancellationToken cancellationToken)
    {
        // Only a refused or checked batch post keeps its own Enabled; every other page shows the batch form with Enabled on.
        BatchEnabled = BatchFirst ? BatchEnabled : true;
        Sources = await _store.ListAsync(cancellationToken);
        TimeoutReadCounts = await LoadTimeoutReadCountsAsync(cancellationToken);
        SavedFilters = await _filters.ListAsync(cancellationToken);
        return Page();
    }

    private async Task<IReadOnlyDictionary<long, OfferReadCounts>> LoadTimeoutReadCountsAsync(CancellationToken cancellationToken)
    {
        var timedOut = Sources.Where(s => s.LastStatus == OfferSourceFetchStatus.Failed && s.FailureReason == RunNowTimeoutReason).ToList();
        if (timedOut.Count == 0)
        {
            return new Dictionary<long, OfferReadCounts>();
        }

        var counts = await _store.ReadCountsAsync(timedOut.Select(s => s.ArchiveKey).ToList(), cancellationToken);
        return timedOut.Where(s => counts.ContainsKey(s.ArchiveKey)).ToDictionary(s => s.Id, s => counts[s.ArchiveKey]);
    }
}
