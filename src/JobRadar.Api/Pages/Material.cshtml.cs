using JobRadar.Core.Database;
using JobRadar.Core.Material;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JobRadar.Api.Pages;

/// <summary>What /material shows.</summary>
public enum MaterialPageState
{
    /// <summary>The add form with no stored items.</summary>
    Empty,

    /// <summary>The form and the list of stored items (after a GET with items, or a successful save or delete).</summary>
    List,

    /// <summary>The form re-rendered with a fixed validation message; nothing was saved.</summary>
    Rejected,

    /// <summary>The private-data guard is closed: no form and no stored text.</summary>
    Locked,
}

/// <summary>
/// GET and POST /material, owner only (the fallback policy): the owner's projects and notes the application helper
/// may cite. Every handler checks, in order, the private-data guard (closed: the locked page, 503 on GET, 403 on a
/// POST, no query), schema readiness (not ready: 503, no query) and only then the database through
/// <see cref="OwnerMaterialStore"/>. A save is validated on the server (antiforgery, kind project or note, title
/// 1–200 and body 1–20,000 characters after CRLF→LF, not blank); a rejected save re-renders the form with 200,
/// clears every refused or overlong field so an overlong value is never echoed, keeps a rejected edit in its edit
/// state (same id, Save changes and Cancel), and logs one content-free event with a reason
/// code and the submitted lengths, never the text. An unknown id on edit, save or delete answers 404. A successful
/// save or delete answers 200 with the list, newest updated_at first.
/// </summary>
public sealed partial class MaterialModel(
    PrivateDataGuard guard,
    SchemaReadinessHealthCheck schema,
    OfferDbContext context,
    TimeProvider timeProvider,
    ILogger<MaterialModel> logger) : PageModel
{
    /// <summary>The headline of the locked page.</summary>
    public const string LockedHeadline = "Your material is not available in this environment.";

    /// <summary>The message of a blank title.</summary>
    public const string BlankTitleMessage = "Write a title.";

    /// <summary>The message of a blank body.</summary>
    public const string BlankBodyMessage = "Write a description.";

    /// <summary>The message of a too-long title; the value is cleared, never echoed.</summary>
    public const string TitleTooLongMessage = "The title is longer than 200 characters. It was cleared; write a shorter one.";

    /// <summary>The message of a too-long body; the value is cleared, never echoed.</summary>
    public const string BodyTooLongMessage = "The description is longer than 20,000 characters. It was cleared; write a shorter one.";

    /// <summary>The message of a kind that is neither project nor note.</summary>
    public const string UnknownKindMessage = "Choose project or note.";

    /// <summary>What the page shows.</summary>
    public MaterialPageState State { get; private set; }

    /// <summary>The stored items, newest updated_at first, ties by id descending.</summary>
    public IReadOnlyList<OwnerMaterial> Items { get; private set; } = [];

    /// <summary>The id of the item the form edits, or null when the form adds.</summary>
    public long? EditingId { get; private set; }

    /// <summary>When the item being edited was last saved.</summary>
    public DateTimeOffset? EditingSavedAt { get; private set; }

    /// <summary>True after a successful save or delete: the "Saved." notice.</summary>
    public bool Saved { get; private set; }

    /// <summary>Why a save was rejected, or <see cref="OwnerMaterialRejection.None"/>.</summary>
    public OwnerMaterialRejection Rejection { get; private set; }

    /// <summary>The fixed validation message of a rejected save.</summary>
    public string? Error { get; private set; }

    /// <summary>The submitted title length the counter shows (after CRLF→LF).</summary>
    public int TitleLength { get; private set; }

    /// <summary>The submitted body length the counter shows (after CRLF→LF).</summary>
    public int BodyLength { get; private set; }

    /// <summary>The id of the item to save or delete; null adds.</summary>
    [BindProperty]
    public long? Id { get; set; }

    /// <summary>The submitted kind: "project" or "note".</summary>
    [BindProperty]
    public string? Kind { get; set; }

    /// <summary>The submitted title.</summary>
    [BindProperty]
    public string? Title { get; set; }

    /// <summary>The submitted body.</summary>
    [BindProperty]
    public string? Body { get; set; }

    /// <summary>Lists the items, or fills the form with the item <paramref name="edit"/> names (404 when unknown).</summary>
    public async Task<IActionResult> OnGetAsync(long? edit, CancellationToken cancellationToken)
    {
        if (await RefuseAsync(StatusCodes.Status503ServiceUnavailable, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (edit is { } id)
        {
            var row = await OwnerMaterialStore.FindAsync(guard, context, id, cancellationToken);
            if (row is null)
            {
                return NotFound();
            }

            EditingId = row.Id;
            EditingSavedAt = row.UpdatedAt;
            Id = row.Id;
            Kind = KindValue(row.Kind);
            Title = row.Title;
            Body = row.Body;
            TitleLength = row.Title.Length;
            BodyLength = row.Body.Length;
        }

        Items = await OwnerMaterialStore.ListAsync(guard, context, cancellationToken);
        State = EditingId is null && Items.Count == 0 ? MaterialPageState.Empty : MaterialPageState.List;
        return Page();
    }

    /// <summary>Adds or updates an item, or re-renders the form with the reason it was rejected.</summary>
    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (await RefuseAsync(StatusCodes.Status403Forbidden, cancellationToken) is { } refused)
        {
            return refused;
        }

        // An unknown id answers 404 even when the fields are invalid: an item deleted while its edit form was
        // open must not render a 200 add form carrying the stale hidden id.
        if (Id is { } id && await OwnerMaterialStore.FindAsync(guard, context, id, cancellationToken) is null)
        {
            return NotFound();
        }

        var submittedTitle = Title ?? string.Empty;
        var submittedBody = Body ?? string.Empty;
        var titleLength = OwnerMaterial.Normalize(submittedTitle).Length;
        var bodyLength = OwnerMaterial.Normalize(submittedBody).Length;
        if (ParseKind(Kind) is not { } kind)
        {
            return await RejectAsync(OwnerMaterialRejection.UnknownKind, titleLength, bodyLength, cancellationToken);
        }

        var rejection = OwnerMaterial.Check(submittedTitle, submittedBody);
        if (rejection != OwnerMaterialRejection.None)
        {
            return await RejectAsync(rejection, titleLength, bodyLength, cancellationToken);
        }

        var row = await OwnerMaterialStore.SaveAsync(guard, context, Id, kind, submittedTitle, submittedBody, timeProvider.GetUtcNow(), cancellationToken);
        if (row is null)
        {
            return NotFound();
        }

        var kindName = row.Kind.ToString();
        LogSaved(logger, row.Id, kindName, row.Title.Length, row.Body.Length);
        await ShowListAsync(cancellationToken);
        return Page();
    }

    /// <summary>Logs one content-free rejection, clears every refused or overlong field and re-renders the form with 200.</summary>
    private async Task<IActionResult> RejectAsync(OwnerMaterialRejection rejection, int titleLength, int bodyLength, CancellationToken cancellationToken)
    {
        var reason = ReasonCode(rejection);
        LogSaveRejected(logger, reason, titleLength, bodyLength);
        if (rejection is OwnerMaterialRejection.BlankTitle or OwnerMaterialRejection.TitleTooLong || titleLength > OwnerMaterial.MaxTitleLength)
        {
            Title = null;
        }

        if (rejection is OwnerMaterialRejection.BlankBody or OwnerMaterialRejection.BodyTooLong || bodyLength > OwnerMaterial.MaxBodyLength)
        {
            Body = null;
        }

        Rejection = rejection;
        Error = Message(rejection);
        TitleLength = titleLength;
        BodyLength = bodyLength;
        State = MaterialPageState.Rejected;
        Items = await OwnerMaterialStore.ListAsync(guard, context, cancellationToken);

        // A rejected edit stays an edit: the form keeps the item's id, Save changes and Cancel, so correcting it
        // updates the original row instead of looking like an add that overwrites it.
        if (Id is { } editingId && Items.FirstOrDefault(item => item.Id == editingId) is { } editing)
        {
            EditingId = editing.Id;
            EditingSavedAt = editing.UpdatedAt;
        }

        return Page();
    }

    /// <summary>Deletes the item <see cref="Id"/> names (404 when unknown), then shows the list.</summary>
    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken cancellationToken)
    {
        if (await RefuseAsync(StatusCodes.Status403Forbidden, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (Id is not { } id)
        {
            return NotFound();
        }

        var deleted = await OwnerMaterialStore.DeleteAsync(guard, context, id, cancellationToken);
        if (!deleted)
        {
            return NotFound();
        }

        LogDeleted(logger, id);
        await ShowListAsync(cancellationToken);
        return Page();
    }

    /// <summary>The form value of a kind.</summary>
    public static string KindValue(OwnerMaterialKind kind) => kind == OwnerMaterialKind.Note ? "note" : "project";

    /// <summary>The kind a form value names, or null when it names neither.</summary>
    public static OwnerMaterialKind? ParseKind(string? kind) => kind?.ToLowerInvariant() switch
    {
        "project" => OwnerMaterialKind.Project,
        "note" => OwnerMaterialKind.Note,
        _ => null,
    };

    private static string Message(OwnerMaterialRejection rejection) => rejection switch
    {
        OwnerMaterialRejection.BlankTitle => BlankTitleMessage,
        OwnerMaterialRejection.BlankBody => BlankBodyMessage,
        OwnerMaterialRejection.TitleTooLong => TitleTooLongMessage,
        OwnerMaterialRejection.BodyTooLong => BodyTooLongMessage,
        _ => UnknownKindMessage,
    };

    private static string ReasonCode(OwnerMaterialRejection rejection) => rejection switch
    {
        OwnerMaterialRejection.BlankTitle => "blank_title",
        OwnerMaterialRejection.BlankBody => "blank_body",
        OwnerMaterialRejection.TitleTooLong => "title_too_long",
        OwnerMaterialRejection.BodyTooLong => "body_too_long",
        _ => "unknown_kind",
    };

    /// <summary>
    /// The guard first (closed: the locked page with <paramref name="lockedStatus"/>), then schema readiness (503),
    /// then the database the context actually targets; null when the request may read and write the material.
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
        State = MaterialPageState.Locked;
        Items = [];
        ResetForm();
        Response.StatusCode = status;
        return Page();
    }

    private async Task ShowListAsync(CancellationToken cancellationToken)
    {
        ResetForm();
        Saved = true;
        Items = await OwnerMaterialStore.ListAsync(guard, context, cancellationToken);
        State = MaterialPageState.List;
    }

    private void ResetForm()
    {
        Id = null;
        Kind = null;
        Title = null;
        Body = null;
        EditingId = null;
        EditingSavedAt = null;
        TitleLength = 0;
        BodyLength = 0;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "material save rejected: {Reason}, title length {TitleLength}, body length {BodyLength}")]
    private static partial void LogSaveRejected(ILogger logger, string reason, int titleLength, int bodyLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "material saved: id {Id}, kind {Kind}, title length {TitleLength}, body length {BodyLength}")]
    private static partial void LogSaved(ILogger logger, long id, string kind, int titleLength, int bodyLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "material deleted: id {Id}")]
    private static partial void LogDeleted(ILogger logger, long id);
}
