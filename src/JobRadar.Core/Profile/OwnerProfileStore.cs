using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Profile;

/// <summary>Reads and saves the <c>owner_profile</c> row. The caller checks the private-data guard first.</summary>
public static class OwnerProfileStore
{
    /// <summary>The saved row (not tracked), or null.</summary>
    public static Task<OwnerProfile?> FindAsync(OfferDbContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.OwnerProfiles.AsNoTracking().SingleOrDefaultAsync(p => p.Id == OwnerProfile.SingletonId, cancellationToken);
    }

    /// <summary>
    /// Saves <paramref name="preferences"/> (which must pass <see cref="OwnerProfile.Check"/>) as the one row, creating it
    /// when there is none; the hard filters are kept. Returns the saved row.
    /// </summary>
    public static async Task<OwnerProfile> SaveAsync(OfferDbContext context, string preferences, DateTimeOffset savedAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var row = await context.OwnerProfiles.SingleOrDefaultAsync(p => p.Id == OwnerProfile.SingletonId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            row = OwnerProfile.Create(preferences, savedAt);
            context.OwnerProfiles.Add(row);
        }
        else
        {
            row.SetPreferences(preferences, savedAt);
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }

    /// <summary>
    /// The saved hard filters, or null when there is no row. Checks the private-data guard against the database
    /// <paramref name="context"/> targets before any query.
    /// </summary>
    public static async Task<HardFilters?> FindHardFiltersAsync(PrivateDataGuard guard, OfferDbContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(context);
        guard.EnsureOpenFor(context);
        var row = await FindAsync(context, cancellationToken).ConfigureAwait(false);
        return row is null ? null : HardFilters.FromJson(row.HardFilters);
    }

    /// <summary>
    /// Saves <paramref name="filters"/> as the row's hard filters, keeping its preferences; a change gives a new version.
    /// Checks the private-data guard against the database <paramref name="context"/> targets before any query. Returns
    /// the saved row, or null when there is no row yet (the preferences are saved first).
    /// </summary>
    public static async Task<OwnerProfile?> SaveHardFiltersAsync(
        PrivateDataGuard guard, OfferDbContext context, HardFilters filters, DateTimeOffset savedAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(filters);
        guard.EnsureOpenFor(context);
        var row = await context.OwnerProfiles.SingleOrDefaultAsync(p => p.Id == OwnerProfile.SingletonId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        row.SetHardFilters(filters.ToJson(), savedAt);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }
}
