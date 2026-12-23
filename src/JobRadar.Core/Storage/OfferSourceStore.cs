using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Storage;

/// <summary>
/// Stores the managed offer sources (<c>offer_sources</c>): add, edit, remove and list, and the last fetch result
/// recorded against the archive key that was fetched. Archive keys are generated, never the display name; archived
/// offers are never deleted or rekeyed. <paramref name="archiveKeyFactory"/> replaces the random key generator
/// (null = <see cref="OfferSource.NewArchiveKey"/>), so tests can force a collision.
/// </summary>
public sealed class OfferSourceStore(OfferDbContext context, Func<string>? archiveKeyFactory = null)
{
    /// <summary>Stores a new source without criteria, with a fresh archive key and no fetch result yet.</summary>
    public Task<OfferSource> AddAsync(string displayName, string kind, string url, string? filter, bool enabled, CancellationToken cancellationToken) =>
        AddAsync(displayName, kind, url, filter, criteria: null, enabled, cancellationToken);

    /// <summary>Stores a new source with <paramref name="criteria"/> (null or JSON text), a fresh archive key and no fetch result yet.</summary>
    public Task<OfferSource> AddAsync(string displayName, string kind, string url, string? filter, string? criteria, bool enabled, CancellationToken cancellationToken) =>
        AddAsync(displayName, kind, url, filter, criteria, readPlan: null, enabled, cancellationToken);

    /// <summary>
    /// Stores a new source with <paramref name="criteria"/> and <paramref name="readPlan"/>: a <see cref="OfferSource.BoardKind"/>
    /// source needs a valid read plan (kept in its canonical JSON form), every other kind none. Throws an
    /// <see cref="ArgumentException"/> naming <c>readPlan</c> and inserts nothing otherwise.
    /// </summary>
    public Task<OfferSource> AddAsync(string displayName, string kind, string url, string? filter, string? criteria, string? readPlan, bool enabled, CancellationToken cancellationToken) =>
        AddAsync(displayName, kind, url, filter, criteria, readPlan, filterId: null, enabled, cancellationToken);

    /// <summary>Like the overload with a read plan, and the source uses the saved filter <paramref name="filterId"/> (null for none).</summary>
    public async Task<OfferSource> AddAsync(string displayName, string kind, string url, string? filter, string? criteria, string? readPlan, long? filterId, bool enabled, CancellationToken cancellationToken)
    {
        OfferSource.ValidateSettings(displayName, kind, url);
        OfferSource.ValidateJson(criteria, nameof(criteria));
        OfferSource.CanonicalReadPlan(kind, readPlan);
        var source = new OfferSource(displayName, await FreshArchiveKeyAsync(cancellationToken).ConfigureAwait(false), kind, url, filter, enabled, DateTimeOffset.UtcNow, criteria, readPlan, filterId);
        context.OfferSources.Add(source);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return source;
    }

    /// <summary>
    /// Saves the settings of the source with <paramref name="id"/>; false when no such row exists. A rename or an
    /// enabled toggle keeps the archive key and every fetch-status value; replacing the kind, URL or filter gets a
    /// fresh archive key and resets all four fetch-status fields in the same update, without touching archived offers.
    /// The stored criteria and read plan are kept.
    /// </summary>
    public Task<bool> EditAsync(long id, string displayName, string kind, string url, string? filter, bool enabled, CancellationToken cancellationToken) =>
        EditAsync(id, displayName, kind, url, filter, keepCriteria: true, criteria: null, keepReadPlan: true, readPlan: null, keepFilterId: true, filterId: null, enabled, cancellationToken);

    /// <summary>
    /// Like the overload without criteria, but also saves <paramref name="criteria"/> (null or JSON text). A change of
    /// criteria, compared as JSON values (whitespace and key order don't count), is a replace like a filter change.
    /// A pending run request is kept either way. The stored read plan is kept.
    /// </summary>
    public Task<bool> EditAsync(long id, string displayName, string kind, string url, string? filter, string? criteria, bool enabled, CancellationToken cancellationToken) =>
        EditAsync(id, displayName, kind, url, filter, keepCriteria: false, criteria, keepReadPlan: true, readPlan: null, keepFilterId: true, filterId: null, enabled, cancellationToken);

    /// <summary>
    /// Like the overload with criteria, but also saves <paramref name="readPlan"/>: a <see cref="OfferSource.BoardKind"/>
    /// source needs a valid read plan, every other kind none (else an <see cref="ArgumentException"/> naming
    /// <c>readPlan</c>, and nothing changes). A plan whose canonical JSON differs from the stored one is a replace: a
    /// fresh archive key and the fetch status reset. The same plan with its keys in another order changes nothing.
    /// </summary>
    public Task<bool> EditAsync(long id, string displayName, string kind, string url, string? filter, string? criteria, string? readPlan, bool enabled, CancellationToken cancellationToken) =>
        EditAsync(id, displayName, kind, url, filter, keepCriteria: false, criteria, keepReadPlan: false, readPlan, keepFilterId: true, filterId: null, enabled, cancellationToken);

    /// <summary>
    /// Like the overload with a read plan, but also points the source at the saved filter <paramref name="filterId"/>
    /// (null for none). A change of the filter id alone is not a replace: the archive key and fetch status stay. The
    /// overloads without it keep the stored filter id.
    /// </summary>
    public Task<bool> EditAsync(long id, string displayName, string kind, string url, string? filter, string? criteria, string? readPlan, long? filterId, bool enabled, CancellationToken cancellationToken) =>
        EditAsync(id, displayName, kind, url, filter, keepCriteria: false, criteria, keepReadPlan: false, readPlan, keepFilterId: false, filterId, enabled, cancellationToken);

    private async Task<bool> EditAsync(
        long id, string displayName, string kind, string url, string? filter, bool keepCriteria, string? criteria, bool keepReadPlan, string? readPlan,
        bool keepFilterId, long? filterId, bool enabled, CancellationToken cancellationToken)
    {
        OfferSource.ValidateSettings(displayName, kind, url);
        OfferSource.ValidateJson(criteria, nameof(criteria));
        var source = await context.OfferSources.FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (source is null)
        {
            return false;
        }

        if (keepCriteria)
        {
            criteria = source.Criteria;
        }

        if (keepReadPlan)
        {
            readPlan = source.ReadPlan;
        }

        // Validated before anything on the tracked row changes, so a refused plan leaves the row as it was.
        var plan = OfferSource.CanonicalReadPlan(kind, readPlan);

        var now = DateTimeOffset.UtcNow;
        source.Rename(displayName, now);
        source.SetEnabled(enabled, now);
        if (!keepFilterId)
        {
            source.UseFilter(filterId, now);
        }

        var replaced = !string.Equals(source.Kind, OfferSource.CanonicalKind(kind), StringComparison.Ordinal)
            || !string.Equals(source.Url, url, StringComparison.Ordinal)
            || !string.Equals(source.Filter, filter, StringComparison.Ordinal)
            || !OfferSource.SameJson(source.Criteria, criteria)
            || !OfferSource.SameJson(source.ReadPlan, plan);
        if (replaced)
        {
            source.Replace(kind, url, filter, criteria, plan, await FreshArchiveKeyAsync(cancellationToken).ConfigureAwait(false), now);
            // Force the four status columns into the same UPDATE as the new key: a result recorded between the read
            // and this save is reset too, even when the tracked values were already null.
            var entry = context.Entry(source);
            entry.Property(s => s.LastRunAt).IsModified = true;
            entry.Property(s => s.LastStatus).IsModified = true;
            entry.Property(s => s.OffersRead).IsModified = true;
            entry.Property(s => s.FailureReason).IsModified = true;
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>A key no offer_sources row and no archived raw offer uses; retries on collision.</summary>
    private async Task<string> FreshArchiveKeyAsync(CancellationToken cancellationToken)
    {
        var generate = archiveKeyFactory ?? OfferSource.NewArchiveKey;
        while (true)
        {
            var candidate = generate();
            var taken = await context.OfferSources.AnyAsync(s => s.ArchiveKey == candidate, cancellationToken).ConfigureAwait(false)
                || await context.RawOffers.AnyAsync(r => r.Source == candidate, cancellationToken).ConfigureAwait(false);
            if (!taken)
            {
                return candidate;
            }
        }
    }

    /// <summary>The managed source with <paramref name="id"/>, or null; never tracked.</summary>
    public async Task<OfferSource?> FindAsync(long id, CancellationToken cancellationToken) =>
        await context.OfferSources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Deletes the source with <paramref name="id"/>; false when no such row exists. Offers archived under its key
    /// are never deleted or rekeyed: there is no foreign key to raw_offers.
    /// </summary>
    public async Task<bool> RemoveAsync(long id, CancellationToken cancellationToken) =>
        await context.OfferSources.Where(s => s.Id == id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false) > 0;

    /// <summary>Every managed source, by id.</summary>
    public async Task<IReadOnlyList<OfferSource>> ListAsync(CancellationToken cancellationToken) =>
        await context.OfferSources.AsNoTracking().OrderBy(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Whether any raw offer is archived under <paramref name="archiveKey"/>.</summary>
    public async Task<bool> HasArchivedOffersAsync(string archiveKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveKey);
        return await context.RawOffers.AnyAsync(r => r.Source == archiveKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records a fetch result against the archive key that was fetched: the UPDATE itself matches the row's current
    /// <see cref="OfferSource.ArchiveKey"/>, so a result for a replaced or unknown key is a silent no-op.
    /// </summary>
    public async Task RecordFetchResultAsync(string archiveKey, OfferSourceFetchResult result, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveKey);
        ArgumentNullException.ThrowIfNull(result);
        if (result.RunAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The run time must be in UTC.", nameof(result));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(result.OffersRead);
        if (result.FailureReason is { Length: > OfferSource.MaxFailureReasonLength })
        {
            throw new ArgumentException($"The failure reason is at most {OfferSource.MaxFailureReasonLength} characters.", nameof(result));
        }

        await context.OfferSources
            .Where(s => s.ArchiveKey == archiveKey)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.LastRunAt, result.RunAt)
                .SetProperty(s => s.LastStatus, result.Status)
                .SetProperty(s => s.OffersRead, result.OffersRead)
                .SetProperty(s => s.FailureReason, result.FailureReason), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Asks for the source with <paramref name="id"/> to run now: sets its run request to the current UTC time,
    /// overwriting an earlier one; false when no such row exists.
    /// </summary>
    public async Task<bool> RequestRunAsync(long id, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        return await context.OfferSources
            .Where(s => s.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RunRequestedAt, now), cancellationToken)
            .ConfigureAwait(false) > 0;
    }

    /// <summary>Every source with a pending run request, oldest request first, then by id; never tracked.</summary>
    public async Task<IReadOnlyList<OfferSource>> ListRunRequestsAsync(CancellationToken cancellationToken) =>
        await context.OfferSources.AsNoTracking()
            .Where(s => s.RunRequestedAt != null)
            .OrderBy(s => s.RunRequestedAt)
            .ThenBy(s => s.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Clears the run request of the source with <paramref name="id"/> only while its archive key is still
    /// <paramref name="archiveKey"/>: one UPDATE matching both, so a request for a source replaced since stays.
    /// True only when a pending request was cleared.
    /// </summary>
    public async Task<bool> ClearRunRequestAsync(long id, string archiveKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveKey);
        return await context.OfferSources
            .Where(s => s.Id == id && s.ArchiveKey == archiveKey && s.RunRequestedAt != null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.RunRequestedAt, (DateTimeOffset?)null), cancellationToken)
            .ConfigureAwait(false) > 0;
    }
}
