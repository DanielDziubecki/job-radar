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

/// <summary>
/// GET and POST /profile, owner only (the fallback policy): the "What I'm looking for" preferences the ranking model
/// reads. Both handlers check, in order, the private-data guard (closed: the locked page, 403 on POST, no query), schema
/// readiness (not ready: 503, no query) and only then the database. A save is validated on the server (antiforgery,
/// 1–8,000 characters after CRLF→LF, not blank); a rejected save re-renders the form with 200 and logs one content-free
/// event with a reason code and the submitted length, never the text.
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

    /// <summary>What the page shows.</summary>
    public ProfilePageState State { get; private set; }

    /// <summary>The text in the box: the saved text, or the rejected submission.</summary>
    [BindProperty]
    public string? Preferences { get; set; }

    /// <summary>The validation message of a rejected save.</summary>
    public string? Error { get; private set; }

    /// <summary>The length the counter shows (after CRLF→LF).</summary>
    public int Length { get; private set; }

    /// <summary>When the saved row was last saved, or null when there is none.</summary>
    public DateTimeOffset? SavedAt { get; private set; }

    /// <summary>True right after a successful save.</summary>
    public bool JustSaved { get; private set; }

    /// <summary>Shows the editor with the saved text, the empty editor, or the locked page.</summary>
    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await RefuseAsync(StatusCodes.Status200OK, cancellationToken) is { } refused)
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
        JustSaved = true;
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
        Response.StatusCode = status;
        return Page();
    }

    private void Show(OwnerProfile? row)
    {
        State = row is null ? ProfilePageState.Empty : ProfilePageState.Saved;
        Preferences = row?.Preferences;
        Length = row?.Preferences.Length ?? 0;
        SavedAt = row?.UpdatedAt;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "profile save rejected: {Reason}, length {Length}")]
    private static partial void LogSaveRejected(ILogger logger, string reason, int length);

    [LoggerMessage(Level = LogLevel.Information, Message = "profile saved, version {ProfileVersion}")]
    private static partial void LogSaved(ILogger logger, string profileVersion);
}
