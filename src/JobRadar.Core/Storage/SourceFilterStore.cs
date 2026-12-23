using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Storage;

/// <summary>A managed source that uses a saved filter: its id and display name.</summary>
public sealed record SourceFilterUser(long Id, string DisplayName);

/// <summary>A saved filter with the sources that use it, by id.</summary>
public sealed record SourceFilterListing(SourceFilter Filter, IReadOnlyList<SourceFilterUser> Sources);

/// <summary>What <see cref="SourceFilterStore.RemoveAsync"/> did.</summary>
public enum SourceFilterRemovalOutcome
{
    /// <summary>The filter was deleted.</summary>
    Removed,

    /// <summary>No filter has that id; nothing was deleted.</summary>
    NotFound,

    /// <summary>Sources use the filter; nothing was deleted.</summary>
    InUse,
}

/// <summary>The outcome of a removal and, when it was refused, the sources that use the filter, by id.</summary>
public sealed record SourceFilterRemoval(SourceFilterRemovalOutcome Outcome, IReadOnlyList<SourceFilterUser> Sources);

/// <summary>
/// Stores the saved filters (<c>source_filters</c>): add, rename, list with the sources that use each, and remove,
/// which refuses while a source's <c>filter_id</c> points to the filter. Names need not be unique.
/// </summary>
public sealed class SourceFilterStore(OfferDbContext context)
{
    /// <summary>
    /// Stores a new saved filter. Throws an <see cref="ArgumentException"/> on a blank or too long name, a blank
    /// sentence, or criteria that are not valid source criteria JSON or carry a board field.
    /// </summary>
    public async Task<SourceFilter> AddAsync(string name, string sentence, string criteria, CancellationToken cancellationToken)
    {
        var filter = new SourceFilter(name, sentence, criteria, DateTimeOffset.UtcNow);
        context.SourceFilters.Add(filter);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return filter;
    }

    /// <summary>Renames the filter with <paramref name="id"/>; false when no such row exists. Throws an <see cref="ArgumentException"/> on an invalid name.</summary>
    public async Task<bool> RenameAsync(long id, string name, CancellationToken cancellationToken)
    {
        SourceFilter.ValidateName(name);
        var filter = await context.SourceFilters.FirstOrDefaultAsync(f => f.Id == id, cancellationToken).ConfigureAwait(false);
        if (filter is null)
        {
            return false;
        }

        filter.Rename(name, DateTimeOffset.UtcNow);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Replaces the sentence and criteria of the filter with <paramref name="id"/>; false when no such row exists.
    /// Throws an <see cref="ArgumentException"/> on a blank sentence or invalid or board-field criteria, changing nothing.
    /// The sources that use the filter keep their own copies: the caller updates them.
    /// </summary>
    public async Task<bool> ReplaceSentenceAsync(long id, string sentence, string criteria, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sentence);
        SourceFilter.CanonicalCriteria(criteria);
        var filter = await context.SourceFilters.FirstOrDefaultAsync(f => f.Id == id, cancellationToken).ConfigureAwait(false);
        if (filter is null)
        {
            return false;
        }

        filter.ReplaceSentence(sentence, criteria, DateTimeOffset.UtcNow);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>The filter with <paramref name="id"/> and the sources that use it, by id; null when no such row exists.</summary>
    public async Task<SourceFilterListing?> FindAsync(long id, CancellationToken cancellationToken)
    {
        var filter = await context.SourceFilters.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id, cancellationToken).ConfigureAwait(false);
        return filter is null ? null : new SourceFilterListing(filter, await UsersAsync(id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Every saved filter by id, each with the sources that use it, by id; never tracked.</summary>
    public async Task<IReadOnlyList<SourceFilterListing>> ListAsync(CancellationToken cancellationToken)
    {
        var filters = await context.SourceFilters.AsNoTracking().OrderBy(f => f.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var users = await context.OfferSources.AsNoTracking()
            .Where(s => s.FilterId != null)
            .OrderBy(s => s.Id)
            .Select(s => new { FilterId = s.FilterId!.Value, s.Id, s.DisplayName })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var byFilter = users.ToLookup(u => u.FilterId, u => new SourceFilterUser(u.Id, u.DisplayName));
        return [.. filters.Select(f => new SourceFilterListing(f, [.. byFilter[f.Id]]))];
    }

    /// <summary>
    /// Deletes the filter with <paramref name="id"/> when no source uses it. Refuses, deleting nothing, while sources
    /// use it and returns them; returns not found for an unknown id. The foreign key restricts the delete as well.
    /// </summary>
    public async Task<SourceFilterRemoval> RemoveAsync(long id, CancellationToken cancellationToken)
    {
        var users = await UsersAsync(id, cancellationToken).ConfigureAwait(false);
        if (users.Count > 0)
        {
            return new SourceFilterRemoval(SourceFilterRemovalOutcome.InUse, users);
        }

        var deleted = await context.SourceFilters.Where(f => f.Id == id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        return new SourceFilterRemoval(deleted > 0 ? SourceFilterRemovalOutcome.Removed : SourceFilterRemovalOutcome.NotFound, []);
    }

    private async Task<IReadOnlyList<SourceFilterUser>> UsersAsync(long id, CancellationToken cancellationToken) =>
        await context.OfferSources.AsNoTracking()
            .Where(s => s.FilterId == id)
            .OrderBy(s => s.Id)
            .Select(s => new SourceFilterUser(s.Id, s.DisplayName))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}
