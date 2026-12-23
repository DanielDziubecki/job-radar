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
/// Owner-only settings and last fetch results for managed sources. A board source is added or edited in two steps:
/// 'Check filter' reads the plain-text filter into criteria (<see cref="SourceFilterParser"/>) and saves nothing; the
/// confirm posts the checked text and criteria back and saves them. RSS rows are legacy: listed, toggled, removed.
/// </summary>
public sealed partial class SourcesModel(
    SchemaReadinessHealthCheck schema, OfferDbContext context, SourceFilterParser parser, IStringLocalizer<SourcesModel> localizer,
    IBoardSetupService boardSetup, PendingBoardSetups pendingSetups, ILogger<SourcesModel> logger) : PageModel
{
    private readonly OfferSourceStore _store = new(context);

    public IReadOnlyList<OfferSource> Sources { get; private set; } = [];

    public const int MaxSettingLength = 2000;

    /// <summary>The request header Scripts/sources-check.js sends to get only the check region back.</summary>
    public const string FragmentHeader = "JobRadar-Fragment";

    /// <summary>How long the script waits for a check before it shows the timed-out message.</summary>
    public const int CheckTimeoutMs = 30_000;

    /// <summary>Whether this Check post asked for the check region alone (<see cref="FragmentHeader"/>: check).</summary>
    public bool CheckFragment { get; private set; }

    /// <summary>The websites a new source can read, in the order the form shows them.</summary>
    public static IReadOnlyList<string> Websites { get; } = [OfferSource.JustJoinItKind, OfferSource.NoFluffJobsKind, OfferSource.BoardKind];

    /// <summary>The board setup shown as a preview, kept server-side under <see cref="PendingSetup"/> until confirm; null otherwise.</summary>
    public PendingBoardSetup? Preview { get; private set; }

    /// <summary>The fixed code of a refused board setup (<see cref="BoardSetupRefusals"/> or <see cref="BoardSetupPageCodes"/>).</summary>
    public string? BoardRefusal { get; private set; }

    /// <summary>A board confirm came with an unknown, expired or mismatched pending setup.</summary>
    public bool SetupExpired { get; private set; }

    public SourceInputError? AddressError { get; private set; }

    /// <summary>The plain message of <see cref="BoardRefusal"/>; a generic one for a code without its own.</summary>
    public string? BoardRefusalMessage => BoardRefusal is not { } code ? null
        : localizer["Refusal_" + code] is { ResourceNotFound: false } message ? message.Value : localizer["RefusalUnknown"].Value;

    /// <summary>Whether the editor is set for a job board added by its address.</summary>
    public bool IsBoardKind => string.Equals(Website, OfferSource.BoardKind, StringComparison.Ordinal);

    public bool Saved { get; private set; }
    public bool SavedEnabled { get; private set; }
    public bool SavedRunNow { get; private set; }
    public bool Removed { get; private set; }
    public bool Toggled { get; private set; }

    /// <summary>The criteria of a successful check (or of a still-valid check on a refused save); null otherwise.</summary>
    public SourceCriteria? CheckedCriteria { get; private set; }

    /// <summary>The parts of the filter the model could not use, from the last check.</summary>
    public IReadOnlyList<string> Unusable { get; private set; } = [];

    /// <summary>The check could not be done: no model configured, a failed call or an invalid answer.</summary>
    public bool CheckFailed { get; private set; }

    public OfferSource? Editing { get; private set; }
    public SourceInputError? NameError { get; private set; }
    public SourceInputError? WebsiteError { get; private set; }
    public SourceInputError? FilterError { get; private set; }
    public SourceInputError? RunNowError { get; private set; }
    public bool Rejected => (NameError ?? WebsiteError ?? FilterError ?? RunNowError ?? AddressError) is not null;

    /// <summary>Whether some row waits for its requested run, so the page script refreshes the list (?handler=Board).</summary>
    public bool RunPending => Sources.Any(s => s.RunRequestedAt is not null);

    public sealed record SourceInputError(string Reason, string Message, int Length);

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

    [BindProperty]
    public bool Enabled { get; set; }

    [BindProperty]
    public bool RunNow { get; set; }

    public async Task<IActionResult> OnGetAsync(long? edit, CancellationToken cancellationToken)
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

        if (edit is { } id)
        {
            if (await _store.FindAsync(id, cancellationToken) is not { } source || !IsBoard(source.Kind))
            {
                return NotFound();
            }

            Editing = source;
            Name = source.DisplayName;
            Website = source.Kind;
            Filter = source.Filter;
            Address = source.Kind == OfferSource.BoardKind ? source.Url : null;
            Enabled = source.Enabled;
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
        Editing = edit is { } id ? Sources.FirstOrDefault(s => s.Id == id && IsBoard(s.Kind)) : null;
        return Partial("_SourcesBoard", this);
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
            return await CheckBoardAsync(name, filter, cancellationToken);
        }

        if (RejectedError() is { } error)
        {
            LogCheckRejected(logger, error.Reason, name.Length, (Website ?? string.Empty).Length, filter.Length);
            return CheckFragment ? Partial("_SourceCheck", this) : await RefusedAsync(cancellationToken);
        }

        var board = website ?? throw new InvalidOperationException("The website has not been validated.");
        if (filter.Length == 0)
        {
            // An empty filter reads the whole board: nothing to ask the model.
            CheckedCriteria = new SourceCriteria([]);
            CheckedFilter = string.Empty;
            LogChecked(logger, name.Length, 0, 0, 0);
            return await CheckResultAsync(cancellationToken);
        }

        var language = await new AppSettingsStore(context).GetLanguageAsync(cancellationToken) ?? AppLanguage.Pl;
        var result = await parser.ParseAsync(filter, board, language, cancellationToken);
        if (!result.Succeeded || result.Criteria is not { } criteria)
        {
            LogCheckFailed(logger, result.FailureReason ?? SourceFilterFailures.AnswerInvalid, name.Length, filter.Length);
            CheckFailed = true;
            return await CheckResultAsync(cancellationToken);
        }

        CheckedCriteria = criteria;
        Unusable = result.Unusable;
        CheckedFilter = filter;
        Criteria = criteria.ToJson();
        LogChecked(logger, name.Length, filter.Length, criteria.Criteria.Count, result.Unusable.Count);
        return await CheckResultAsync(cancellationToken);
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

        Validate(name, website, filter);
        var confirmed = FilterError is null ? ConfirmedCriteria(filter) : null;
        RunNowError = RunNow && !Enabled ? new("run_now_disabled", localizer["RunNowDisabled"], 0) : null;
        if (RejectedError() is { } error)
        {
            LogRejected(logger, error.Reason, name.Length, (Website ?? string.Empty).Length, filter.Length);
            CheckedCriteria = filter.Length > 0 ? confirmed : null;
            if (CheckedCriteria is null)
            {
                CheckedFilter = null;
                Criteria = null;
            }

            return await RefusedAsync(cancellationToken);
        }

        var kind = website ?? throw new InvalidOperationException("The website has not been validated.");
        var url = kind == OfferSource.JustJoinItKind ? JustJoinItOfferSource.SearchEndpoint : NoFluffJobsOfferSource.ListingEndpoint;
        var savedFilter = filter.Length == 0 ? null : filter;
        var savedCriteria = savedFilter is null ? null : confirmed?.ToJson();
        long savedId;
        if (Id is { } id)
        {
            if (!await _store.EditAsync(id, name, kind, url, savedFilter, savedCriteria, Enabled, cancellationToken))
            {
                return NotFound();
            }

            savedId = id;
        }
        else
        {
            savedId = (await _store.AddAsync(name, kind, url, savedFilter, savedCriteria, Enabled, cancellationToken)).Id;
        }

        if (RunNow)
        {
            await _store.RequestRunAsync(savedId, cancellationToken);
        }

        LogSaved(logger, savedId, kind, name.Length, filter.Length, confirmed?.Criteria.Count ?? 0, RunNow);
        Saved = true;
        SavedEnabled = Enabled;
        SavedRunNow = RunNow;
        ResetEditor();
        return await BoardAsync(cancellationToken);
    }

    /// <summary>The Board check: address, filter, setup and test read; the result is kept server-side and previewed.</summary>
    private async Task<IActionResult> CheckBoardAsync(string name, string filter, CancellationToken cancellationToken)
    {
        var address = (Address ?? string.Empty).Trim();
        AddressError = address.Length == 0 ? new("blank_address", localizer["BlankAddress"], address.Length)
            : address.Length > MaxSettingLength ? new("address_too_long", localizer["AddressTooLong", Number(MaxSettingLength)], address.Length)
            : !Uri.TryCreate(address, UriKind.Absolute, out var parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
                ? new("address_not_http", localizer["AddressNotHttp"], address.Length) : null;
        if ((AddressError ?? RejectedError()) is { } error)
        {
            LogCheckRejected(logger, error.Reason, name.Length, (Website ?? string.Empty).Length, filter.Length);
            Address = AddressError is { Reason: "address_too_long" } ? null : Address;
            return await RefusedAsync(cancellationToken);
        }

        var uri = new Uri(address, UriKind.Absolute);
        SourceCriteria criteria;
        if (filter.Length == 0)
        {
            criteria = new SourceCriteria([]);
        }
        else
        {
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
        if (outcome.TestRead is not { } testRead)
        {
            BoardRefusal = outcome.RefusalCode ?? BoardSetupRefusals.SetupFailed;
            LogBoardRefused(logger, BoardRefusal, address.Length, filter.Length);
            return await BoardAsync(cancellationToken);
        }

        Preview = new PendingBoardSetup(
            Editing?.Id, address, filter, criteria, testRead.VerifiedPlan, testRead.Samples, testRead.AppliedCriteria, testRead.JudgedAfterReading, outcome.Warnings);
        PendingSetup = pendingSetups.Add(Preview);
        Address = address;
        LogBoardChecked(logger, address.Length, filter.Length, criteria.Criteria.Count, testRead.Samples.Count, testRead.AppliedCriteria.Count, outcome.Warnings.Count);
        return await BoardAsync(cancellationToken);
    }

    /// <summary>The Board confirm: saves the address, filter, criteria and verified plan of the pending setup, then drops it.</summary>
    private async Task<IActionResult> ConfirmBoardAsync(string name, CancellationToken cancellationToken)
    {
        var pending = pendingSetups.Find(PendingSetup);
        if (pending is null || pending.SourceId != Id || PendingSetup is not { } pendingId)
        {
            SetupExpired = true;
            PendingSetup = null;
            LogRejected(logger, BoardSetupPageCodes.SetupExpired, name.Length, (Website ?? string.Empty).Length, (Filter ?? string.Empty).Length);
            return await BoardAsync(cancellationToken);
        }

        Validate(name, OfferSource.BoardKind, pending.Filter);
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
        if (Id is { } id)
        {
            if (!await _store.EditAsync(id, name, OfferSource.BoardKind, pending.Address, savedFilter, savedCriteria, plan, Enabled, cancellationToken))
            {
                return NotFound();
            }

            savedId = id;
        }
        else
        {
            savedId = (await _store.AddAsync(name, OfferSource.BoardKind, pending.Address, savedFilter, savedCriteria, plan, Enabled, cancellationToken)).Id;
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

    /// <summary>The criteria posted from a check of exactly <paramref name="filter"/>, or null with <see cref="FilterError"/> set.</summary>
    private SourceCriteria? ConfirmedCriteria(string filter)
    {
        if (filter.Length == 0)
        {
            return null;
        }

        string message = localizer["UncheckedFilter"];
        if (string.IsNullOrEmpty(Criteria))
        {
            FilterError = new("unchecked_filter", message, filter.Length);
            return null;
        }

        if (!string.Equals(CheckedFilter, filter, StringComparison.Ordinal))
        {
            FilterError = new("filter_changed", localizer["FilterChanged"], filter.Length);
            return null;
        }

        try
        {
            return SourceCriteria.FromJson(Criteria);
        }
        catch (FormatException)
        {
            FilterError = new("invalid_criteria", message, filter.Length);
            return null;
        }
    }

    private async Task<bool> FindEditingAsync(CancellationToken cancellationToken)
    {
        if (Id is not { } sourceId)
        {
            return true;
        }

        Editing = await _store.FindAsync(sourceId, cancellationToken);
        if (Editing is { Kind: OfferSource.RssKind })
        {
            // A legacy RSS row is never edited through the form.
            WebsiteError = new("legacy_source", localizer["LegacySource"], 0);
        }

        return Editing is not null;
    }

    private static bool IsBoard(string kind) => Websites.Contains(kind, StringComparer.Ordinal);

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

    private SourceInputError? RejectedError() => WebsiteError ?? NameError ?? FilterError ?? RunNowError;

    /// <summary>A refused check or save: keeps what was typed, except a value that is itself the refused one.</summary>
    private async Task<PageResult> RefusedAsync(CancellationToken cancellationToken)
    {
        Name = NameError is null ? Name : null;
        Website = CanonicalWebsite(Website) ?? Editing?.Kind;
        Filter = FilterError is { Reason: "filter_too_long" or "blank_filter" } ? null : Filter;
        Address = Website == OfferSource.BoardKind ? Address : null;
        return await BoardAsync(cancellationToken);
    }

    private void ResetEditor()
    {
        Editing = null;
        Name = null;
        Website = OfferSource.JustJoinItKind;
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
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "source check rejected: {Reason}, name length {NameLength}, website length {WebsiteLength}, filter length {FilterLength}")]
    private static partial void LogCheckRejected(ILogger logger, string reason, int nameLength, int websiteLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "source filter checked: name length {NameLength}, filter length {FilterLength}, criteria {CriteriaCount}, unusable parts {UnusableCount}")]
    private static partial void LogChecked(ILogger logger, int nameLength, int filterLength, int criteriaCount, int unusableCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "source filter check failed: {Reason}, name length {NameLength}, filter length {FilterLength}")]
    private static partial void LogCheckFailed(ILogger logger, string reason, int nameLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "source save rejected: {Reason}, name length {NameLength}, website length {WebsiteLength}, filter length {FilterLength}")]
    private static partial void LogRejected(ILogger logger, string reason, int nameLength, int websiteLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "source saved: id {Id}, kind {Kind}, name length {NameLength}, filter length {FilterLength}, criteria {CriteriaCount}, run now {RunNow}")]
    private static partial void LogSaved(ILogger logger, long id, string kind, int nameLength, int filterLength, int criteriaCount, bool runNow);

    [LoggerMessage(Level = LogLevel.Information, Message = "board setup refused: {Code}, address length {AddressLength}, filter length {FilterLength}")]
    private static partial void LogBoardRefused(ILogger logger, string code, int addressLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "board set up: address length {AddressLength}, filter length {FilterLength}, criteria {CriteriaCount}, samples {SampleCount}, applied {AppliedCount}, warnings {WarningCount}")]
    private static partial void LogBoardChecked(ILogger logger, int addressLength, int filterLength, int criteriaCount, int sampleCount, int appliedCount, int warningCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "source toggled: id {Id}, enabled {Enabled}")]
    private static partial void LogToggled(ILogger logger, long id, bool enabled);

    [LoggerMessage(Level = LogLevel.Information, Message = "source removed: id {Id}")]
    private static partial void LogRemoved(ILogger logger, long id);

    private async Task<bool> IsReadyAsync(CancellationToken cancellationToken) =>
        (await schema.CheckHealthAsync(new HealthCheckContext(), cancellationToken)).Status == HealthStatus.Healthy;

    /// <summary>The check region alone for a scripted check, otherwise the full page.</summary>
    private async Task<IActionResult> CheckResultAsync(CancellationToken cancellationToken) =>
        CheckFragment ? Partial("_SourceCheck", this) : await BoardAsync(cancellationToken);

    private async Task<PageResult> BoardAsync(CancellationToken cancellationToken)
    {
        Sources = await _store.ListAsync(cancellationToken);
        return Page();
    }
}
