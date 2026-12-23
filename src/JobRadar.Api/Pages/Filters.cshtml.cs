using System.ComponentModel.DataAnnotations;
using System.Globalization;
using JobRadar.Core.Database;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Localization;

namespace JobRadar.Api.Pages;

/// <summary>
/// Owner-only list of the saved filters (<see cref="SourceFilterStore"/>) with the sources that use each. A rename
/// changes only the filter's name; a remove is refused while a source uses the filter. New filters are made on /sources.
/// </summary>
public sealed partial class FiltersModel(
    SchemaReadinessHealthCheck schema, OfferDbContext context, IStringLocalizer<FiltersModel> localizer, ILogger<FiltersModel> logger) : PageModel
{
    private readonly SourceFilterStore _store = new(context);

    public IReadOnlyList<SourceFilterListing> Filters { get; private set; } = [];

    /// <summary>The filter whose rename form is open, or null.</summary>
    public long? Renaming { get; private set; }

    /// <summary>The fixed message of a refused rename, or null.</summary>
    public string? NameError { get; private set; }

    public bool Renamed { get; private set; }
    public bool Removed { get; private set; }

    /// <summary>The filter whose removal was refused, with the sources that use it, from the store.</summary>
    public SourceFilterListing? Refused { get; private set; }

    [BindProperty]
    public long? Id { get; set; }

    [BindProperty]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Name { get; set; }

    public async Task<IActionResult> OnGetAsync(long? rename, CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return NotFound();
        }

        Filters = await _store.ListAsync(cancellationToken);
        if (rename is { } id)
        {
            if (Find(id) is not { } filter)
            {
                return NotFound();
            }

            Renaming = id;
            Name = filter.Filter.Name;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostRenameAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        if (Id is not { } id)
        {
            return NotFound();
        }

        var name = Name ?? string.Empty;
        var reason = string.IsNullOrWhiteSpace(name) ? "blank_name" : name.Length > SourceFilter.MaxNameLength ? "name_too_long" : null;
        if (reason is not null)
        {
            Filters = await _store.ListAsync(cancellationToken);
            if (Find(id) is null)
            {
                return NotFound();
            }

            LogRenameRejected(logger, id, reason, name.Length);
            NameError = reason == "blank_name"
                ? localizer["BlankName"]
                : localizer["NameTooLong", SourceFilter.MaxNameLength.ToString("N0", CultureInfo.CurrentCulture)];
            Renaming = id;
            Name = null;
            return Page();
        }

        if (!await _store.RenameAsync(id, name, cancellationToken))
        {
            return NotFound();
        }

        LogRenamed(logger, id, name.Length);
        Renamed = true;
        Name = null;
        Filters = await _store.ListAsync(cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken cancellationToken)
    {
        if (!await IsReadyAsync(cancellationToken))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ModelState.IsValid)
        {
            return BadRequest();
        }

        if (Id is not { } id)
        {
            return NotFound();
        }

        var removal = await _store.RemoveAsync(id, cancellationToken);
        if (removal.Outcome == SourceFilterRemovalOutcome.NotFound)
        {
            return NotFound();
        }

        Filters = await _store.ListAsync(cancellationToken);
        if (removal.Outcome == SourceFilterRemovalOutcome.InUse)
        {
            LogRemoveRefused(logger, id, removal.Sources.Count);
            Refused = Find(id) is { } listing ? listing with { Sources = removal.Sources } : null;
            return Page();
        }

        LogRemoved(logger, id);
        Removed = true;
        return Page();
    }

    private SourceFilterListing? Find(long id) => Filters.FirstOrDefault(f => f.Filter.Id == id);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter renamed: id {Id}, name length {NameLength}")]
    private static partial void LogRenamed(ILogger logger, long id, int nameLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter rename rejected: id {Id}, {Reason}, name length {NameLength}")]
    private static partial void LogRenameRejected(ILogger logger, long id, string reason, int nameLength);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter remove refused: id {Id}, used by {SourceCount} sources")]
    private static partial void LogRemoveRefused(ILogger logger, long id, int sourceCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "filter removed: id {Id}")]
    private static partial void LogRemoved(ILogger logger, long id);

    private async Task<bool> IsReadyAsync(CancellationToken cancellationToken) =>
        (await schema.CheckHealthAsync(new HealthCheckContext(), cancellationToken)).Status == HealthStatus.Healthy;
}
