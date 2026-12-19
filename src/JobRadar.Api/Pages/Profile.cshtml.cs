using JobRadar.Core.Database;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JobRadar.Api.Pages;

/// <summary>What /profile shows.</summary>
public enum ProfilePageState
{
    /// <summary>The editor with no saved row.</summary>
    Empty,

    /// <summary>The editor with the saved text (after a GET with a row, or a successful save).</summary>
    Saved,

    /// <summary>The editor re-rendered with the submitted text and a validation message; nothing was saved.</summary>
    Rejected,

    /// <summary>The private-data guard is closed: no editor and no stored text.</summary>
    Locked,
}

/// <summary>What the hard-filters section of /profile shows.</summary>
public enum HardFiltersState
{
    /// <summary>The stored filters (or none).</summary>
    Shown,

    /// <summary>The stored filters after a successful save.</summary>
    Saved,

    /// <summary>A refused save: the valid fields as submitted, the refused ones empty with their message.</summary>
    Rejected,
}

/// <summary>The nine inputs of the hard-filters form (<c>HardFilters.*</c>).</summary>
public sealed class HardFiltersForm
{
    /// <summary>Company names, comma-separated.</summary>
    public string? Company { get; set; }

    /// <summary>Seniority levels, comma-separated.</summary>
    public string? Seniority { get; set; }

    /// <summary>Contract types, comma-separated.</summary>
    public string? ContractType { get; set; }

    /// <summary>Work modes, comma-separated.</summary>
    public string? WorkMode { get; set; }

    /// <summary>Locations, comma-separated.</summary>
    public string? Location { get; set; }

    /// <summary>Skills, comma-separated.</summary>
    public string? Skill { get; set; }

    /// <summary>The salary floor's amount.</summary>
    public string? SalaryAmount { get; set; }

    /// <summary>The salary floor's currency.</summary>
    public string? SalaryCurrency { get; set; }

    /// <summary>The salary floor's period: hour, day, month or year.</summary>
    public string? SalaryPeriod { get; set; }

    /// <summary>The form as the validator's input.</summary>
    public HardFilterInput ToInput() =>
        new(Company, Seniority, ContractType, WorkMode, Location, Skill, SalaryAmount, SalaryCurrency, SalaryPeriod);

    /// <summary>The form showing <paramref name="input"/>.</summary>
    public static HardFiltersForm From(HardFilterInput input) => new()
    {
        Company = input.Company,
        Seniority = input.Seniority,
        ContractType = input.ContractType,
        WorkMode = input.WorkMode,
        Location = input.Location,
        Skill = input.Skill,
        SalaryAmount = input.SalaryAmount,
        SalaryCurrency = input.SalaryCurrency,
        SalaryPeriod = input.SalaryPeriod,
    };

    /// <summary>Blanks every input of <paramref name="field"/>, so a refused value is never shown again.</summary>
    public void Clear(HardFilterField field)
    {
        switch (field)
        {
            case HardFilterField.Company: Company = null; break;
            case HardFilterField.Seniority: Seniority = null; break;
            case HardFilterField.ContractType: ContractType = null; break;
            case HardFilterField.WorkMode: WorkMode = null; break;
            case HardFilterField.Location: Location = null; break;
            case HardFilterField.Skill: Skill = null; break;
            default:
                SalaryAmount = null;
                SalaryCurrency = null;
                SalaryPeriod = null;
                break;
        }
    }
}

/// <summary>
/// GET and POST /profile, owner only (the fallback policy): the "What I'm looking for" preferences the ranking model
/// reads. Both handlers check, in order, the private-data guard (closed: the locked page, 503 on GET, 403 on a preferences POST, no query), schema
/// readiness (not ready: 503, no query) and only then the database. A save is validated on the server (antiforgery,
/// 1–8,000 characters after CRLF→LF, not blank); a rejected save re-renders the form with 200 and logs one content-free
/// event with a reason code and the submitted length, never the text. The hard-filters form posts to
/// <c>?handler=HardFilters</c>: with the guard closed it answers 503 before validation or any query (GET with a closed
/// guard also answers 503); otherwise it validates with <see cref="HardFilters.Validate"/>, saves through
/// <see cref="OwnerProfileStore.SaveHardFiltersAsync"/> or answers 422 with a fixed message per refused field, and logs
/// field names only.
/// </summary>
public sealed partial class ProfileModel(
    PrivateDataGuard guard,
    SchemaReadinessHealthCheck schema,
    OfferDbContext context,
    TimeProvider timeProvider,
    ILogger<ProfileModel> logger) : PageModel
{
    /// <summary>The message of a too-long save with <paramref name="length"/> characters.</summary>
    public static string TooLongMessage(int length) =>
        $"Too long: {length.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} characters. Keep it to 8,000 or fewer.";

    /// <summary>The message of a blank save.</summary>
    public const string BlankMessage = "Write at least a few words; blank text can't be saved.";

    /// <summary>The headline of the locked page.</summary>
    public const string LockedHeadline = "Your profile is locked in this environment.";

    /// <summary>The message of a refused hard-filter field: fixed text, never the submitted value.</summary>
    public static string HardFilterMessage(HardFilterError error) => error switch
    {
        HardFilterError.EmptyValue => "A value between two commas is empty. Remove the extra comma.",
        HardFilterError.UnknownWorkMode => "Unknown work mode. Use remote, hybrid, office or on-site.",
        HardFilterError.PartialSalaryFloor => "Fill in amount, currency and period, or leave all three blank.",
        HardFilterError.SalaryAmount => "Amount is not a number of at least 0. Use digits and a dot, like 180.50.",
        HardFilterError.SalaryCurrency => "Currency is not 3 letters, like PLN.",
        _ => "Period is not hour, day, month or year.",
    };

    /// <summary>The message of a hard-filter save before any preferences are saved.</summary>
    public const string NoProfileYetMessage = "Save your preferences first; hard filters are added to that profile.";

    /// <summary>What the page shows.</summary>
    public ProfilePageState State { get; private set; }

    /// <summary>The text in the box: the saved text, or the rejected submission.</summary>
    [BindProperty]
    public string? Preferences { get; set; }

    /// <summary>The hard-filters inputs: the stored filters, or a refused submission with its refused fields blank.</summary>
    [BindProperty]
    public HardFiltersForm HardFilters { get; set; } = new();

    /// <summary>What the hard-filters section shows.</summary>
    public HardFiltersState FiltersState { get; private set; }

    /// <summary>The refused hard-filter fields and why.</summary>
    public IReadOnlyDictionary<HardFilterField, HardFilterError> FilterErrors { get; private set; } = new Dictionary<HardFilterField, HardFilterError>();

    /// <summary>How many of the seven rules the stored filters set.</summary>
    public int RuleCount { get; private set; }

    /// <summary>Set when a hard-filter save was refused because no profile row exists yet.</summary>
    public string? FiltersNotice { get; private set; }

    /// <summary>The validation message of a rejected save.</summary>
    public string? Error { get; private set; }

    /// <summary>The length the counter shows (after CRLF→LF).</summary>
    public int Length { get; private set; }

    /// <summary>When the saved row was last saved, or null when there is none.</summary>
    public DateTimeOffset? SavedAt { get; private set; }

    /// <summary>Shows the editor with the saved text, the empty editor, or the locked page.</summary>
    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await RefuseAsync(StatusCodes.Status503ServiceUnavailable, cancellationToken) is { } refused)
        {
            return refused;
        }

        var row = await OwnerProfileStore.FindAsync(context, cancellationToken);
        Show(row);
        return Page();
    }

    /// <summary>Saves the preferences, or re-renders the form with the reason it was rejected.</summary>
    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (await RefuseAsync(StatusCodes.Status403Forbidden, cancellationToken) is { } refused)
        {
            return refused;
        }

        var submitted = Preferences ?? string.Empty;
        var length = OwnerProfile.Normalize(submitted).Length;
        var rejection = OwnerProfile.Check(submitted);
        if (rejection != PreferencesRejection.None)
        {
            var reason = rejection == PreferencesRejection.TooLong ? "too_long" : "blank";
            LogSaveRejected(logger, reason, length);
            var saved = await OwnerProfileStore.FindAsync(context, cancellationToken);
            State = ProfilePageState.Rejected;
            Length = length;
            SavedAt = saved?.UpdatedAt;
            Error = rejection == PreferencesRejection.TooLong
                ? TooLongMessage(length)
                : BlankMessage;
            return Page();
        }

        var row = await OwnerProfileStore.SaveAsync(context, submitted, timeProvider.GetUtcNow(), cancellationToken);
        LogSaved(logger, row.Version);
        Show(row);
        return Page();
    }

    /// <summary>Saves the hard filters, or re-renders the section with a fixed message per refused field (422).</summary>
    public async Task<IActionResult> OnPostHardFiltersAsync(CancellationToken cancellationToken)
    {
        if (await RefuseAsync(StatusCodes.Status503ServiceUnavailable, cancellationToken) is { } refused)
        {
            return refused;
        }

        var validation = JobRadar.Core.Profile.HardFilters.Validate(HardFilters.ToInput());
        if (validation.Filters is not { } filters)
        {
            var fields = string.Join(",", validation.Errors.Keys.Order());
            LogHardFiltersRejected(logger, fields);
            var stored = await OwnerProfileStore.FindAsync(context, cancellationToken);
            Show(stored, keepForm: true);
            foreach (var field in validation.Errors.Keys)
            {
                HardFilters.Clear(field);
            }

            FiltersState = HardFiltersState.Rejected;
            FilterErrors = validation.Errors;
            Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            return Page();
        }

        var row = await OwnerProfileStore.SaveHardFiltersAsync(guard, context, filters, timeProvider.GetUtcNow(), cancellationToken);
        if (row is null)
        {
            Show(null);
            FiltersNotice = NoProfileYetMessage;
            Response.StatusCode = StatusCodes.Status409Conflict;
            return Page();
        }

        LogHardFiltersSaved(logger, filters.RuleCount, row.Version);
        Show(row);
        FiltersState = HardFiltersState.Saved;
        return Page();
    }

    /// <summary>
    /// The guard first (closed: the locked page with <paramref name="lockedStatus"/>), then schema readiness (503), then
    /// the database the context actually targets; null when the request may read and write the profile.
    /// </summary>
    private async Task<IActionResult?> RefuseAsync(int lockedStatus, CancellationToken cancellationToken)
    {
        if (!guard.Evaluate().IsOpen)
        {
            return Locked(lockedStatus);
        }

        var ready = await schema.CheckHealthAsync(new HealthCheckContext(), cancellationToken);
        if (ready.Status != HealthStatus.Healthy)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            guard.EnsureOpenFor(context);
        }
        catch (PrivateDataLockedException)
        {
            return Locked(lockedStatus);
        }

        return null;
    }

    private PageResult Locked(int status)
    {
        State = ProfilePageState.Locked;
        Preferences = null;
        HardFilters = new HardFiltersForm();
        Response.StatusCode = status;
        return Page();
    }

    private void Show(OwnerProfile? row, bool keepForm = false)
    {
        State = row is null ? ProfilePageState.Empty : ProfilePageState.Saved;
        Preferences = row?.Preferences;
        Length = row?.Preferences.Length ?? 0;
        SavedAt = row?.UpdatedAt;
        var stored = row is null ? JobRadar.Core.Profile.HardFilters.None : JobRadar.Core.Profile.HardFilters.FromJson(row.HardFilters);
        RuleCount = stored.RuleCount;
        if (!keepForm)
        {
            HardFilters = HardFiltersForm.From(stored.ToInput());
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "profile save rejected: {Reason}, length {Length}")]
    private static partial void LogSaveRejected(ILogger logger, string reason, int length);

    [LoggerMessage(Level = LogLevel.Information, Message = "hard filters save rejected: fields {Fields}")]
    private static partial void LogHardFiltersRejected(ILogger logger, string fields);

    [LoggerMessage(Level = LogLevel.Information, Message = "hard filters saved: {RuleCount} rules, version {ProfileVersion}")]
    private static partial void LogHardFiltersSaved(ILogger logger, int ruleCount, string profileVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "profile saved, version {ProfileVersion}")]
    private static partial void LogSaved(ILogger logger, string profileVersion);
}
