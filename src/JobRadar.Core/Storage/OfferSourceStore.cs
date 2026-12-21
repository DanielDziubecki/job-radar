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
    /// <summary>Stores a new source with a fresh archive key and no fetch result yet.</summary>
    public async Task<OfferSource> AddAsync(string displayName, string kind, string url, string? filter, bool enabled, CancellationToken cancellationToken)
    {
        OfferSource.ValidateSettings(displayName, kind, url);
        var source = new OfferSource(displayName, await FreshArchiveKeyAsync(cancellationToken).ConfigureAwait(false), kind, url, filter, enabled, DateTimeOffset.UtcNow);
        context.OfferSources.Add(source);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return source;
    }

    /// <summary>
    /// Saves the settings of the source with <paramref name="id"/>; false when no such row exists. A rename or an
    /// enabled toggle keeps the archive key and every fetch-status value; replacing the kind, URL or filter gets a
    /// fresh archive key and resets all four fetch-status fields in the same update, without touching archived offers.
    /// </summary>
    public async Task<bool> EditAsync(long id, string displayName, string kind, string url, string? filter, bool enabled, CancellationToken cancellationToken)
    {
        OfferSource.ValidateSettings(displayName, kind, url);
        var source = await context.OfferSources.FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (source is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        source.Rename(displayName, now);
        source.SetEnabled(enabled, now);
        var replaced = !string.Equals(source.Kind, OfferSource.CanonicalKind(kind), StringComparison.Ordinal)
            || !string.Equals(source.Url, url, StringComparison.Ordinal)
            || !string.Equals(source.Filter, filter, StringComparison.Ordinal);
        if (replaced)
        {
            source.Replace(kind, url, filter, await FreshArchiveKeyAsync(cancellationToken).ConfigureAwait(false), now);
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
}
