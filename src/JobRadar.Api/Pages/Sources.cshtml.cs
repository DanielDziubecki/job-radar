using System.ComponentModel.DataAnnotations;
using JobRadar.Core.Database;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JobRadar.Api.Pages;

/// <summary>Owner-only settings and last fetch results for managed sources.</summary>
public sealed partial class SourcesModel(SchemaReadinessHealthCheck schema, OfferDbContext context, ILogger<SourcesModel> logger) : PageModel
{
    private readonly OfferSourceStore _store = new(context);

    public IReadOnlyList<OfferSource> Sources { get; private set; } = [];

    public const int MaxSettingLength = 2000;

    public bool Saved { get; private set; }
    public bool SavedEnabled { get; private set; }
    public bool Removed { get; private set; }

    public OfferSource? Editing { get; private set; }
    public SourceInputError? NameError { get; private set; }
    public SourceInputError? KindError { get; private set; }
    public SourceInputError? AddressError { get; private set; }
    public SourceInputError? FilterError { get; private set; }
    public bool Rejected => (NameError ?? KindError ?? AddressError ?? FilterError) is not null;

    public sealed record SourceInputError(string Reason, string Message, int Length);

    [BindProperty]
    public long? Id { get; set; }

    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Name { get; set; }

    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Kind { get; set; }

    [BindProperty(Name = "Url")]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Address { get; set; }

    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Filter { get; set; }

    [BindProperty]
    public bool Enabled { get; set; }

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
            if (await _store.FindAsync(id, cancellationToken) is not { } source)
            {
                return NotFound();
            }

            Editing = source;
            Name = source.DisplayName;
            Kind = source.Kind;
            Address = source.Url;
            Filter = source.Filter;
            Enabled = source.Enabled;
        }

        return await BoardAsync(cancellationToken);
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

        if (Id is { } sourceId)
        {
            Editing = await _store.FindAsync(sourceId, cancellationToken);
            if (Editing is null)
            {
                return NotFound();
            }
        }

        var name = Name ?? string.Empty;
        var kind = Kind ?? string.Empty;
        var url = Address ?? string.Empty;
        var filter = Filter ?? string.Empty;
        var canonicalKind = CanonicalKind(kind);
        Validate(name, kind, url, filter, canonicalKind);
        if ((NameError ?? KindError ?? AddressError ?? FilterError) is { } error)
        {
            LogRejected(logger, error.Reason, name.Length, kind.Length, url.Length, filter.Length);
            Name = NameError is null ? Name : null;
            Kind = canonicalKind;
            Address = AddressError is null ? Address : null;
            Filter = FilterError is null ? Filter : null;
            return await BoardAsync(cancellationToken);
        }

        var savedKind = canonicalKind ?? throw new InvalidOperationException("The kind has not been validated.");
        var savedFilter = filter.Length == 0 ? null : filter;
        long savedId;
        if (Id is { } id)
        {
            if (!await _store.EditAsync(id, name, savedKind, url, savedFilter, Enabled, cancellationToken))
            {
                return NotFound();
            }

            savedId = id;
        }
        else
        {
            savedId = (await _store.AddAsync(name, savedKind, url, savedFilter, Enabled, cancellationToken)).Id;
        }

        LogSaved(logger, savedId, savedKind, name.Length, url.Length, filter.Length);
        Saved = true;
        SavedEnabled = Enabled;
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

    private static string? CanonicalKind(string kind)
    {
        try
        {
            return OfferSource.CanonicalKind(kind);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private void Validate(string name, string kind, string url, string filter, string? canonicalKind)
    {
        NameError = string.IsNullOrWhiteSpace(name) ? new("blank_name", "Write a name.", name.Length)
            : name.Length > OfferSource.MaxDisplayNameLength ? new("name_too_long", "The name is longer than 100 characters.", name.Length) : null;
        KindError = canonicalKind is null ? new("unknown_kind", "Choose justjoin.it, No Fluff Jobs or RSS / Atom.", kind.Length) : null;
        const string addressMessage = "Enter an absolute http or https address.";
        AddressError = string.IsNullOrWhiteSpace(url) ? new("blank_address", addressMessage, url.Length)
            : url.Length > MaxSettingLength ? new("address_too_long", "The address is longer than 2,000 characters.", url.Length)
            : !Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                ? new("invalid_address", addressMessage, url.Length) : null;
        FilterError = filter.Length > MaxSettingLength ? new("filter_too_long", "The filter is longer than 2,000 characters.", filter.Length)
            : filter.Length > 0 && string.IsNullOrWhiteSpace(filter) ? new("blank_filter", "Enter a filter or leave it empty.", filter.Length) : null;
    }

    private void ResetEditor()
    {
        Editing = null;
        Name = null;
        Kind = OfferSource.JustJoinItKind;
        Address = null;
        Filter = null;
        Enabled = true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "source save rejected: {Reason}, name length {NameLength}, kind length {KindLength}, address length {UrlLength}, filter length {FilterLength}")]
    private static partial void LogRejected(ILogger logger, string reason, int nameLength, int kindLength, int urlLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "source saved: id {Id}, kind {Kind}, name length {NameLength}, address length {UrlLength}, filter length {FilterLength}")]
    private static partial void LogSaved(ILogger logger, long id, string kind, int nameLength, int urlLength, int filterLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "source removed: id {Id}")]
    private static partial void LogRemoved(ILogger logger, long id);

    private async Task<bool> IsReadyAsync(CancellationToken cancellationToken) =>
        (await schema.CheckHealthAsync(new HealthCheckContext(), cancellationToken)).Status == HealthStatus.Healthy;

    private async Task<PageResult> BoardAsync(CancellationToken cancellationToken)
    {
        Sources = await _store.ListAsync(cancellationToken);
        return Page();
    }
}
