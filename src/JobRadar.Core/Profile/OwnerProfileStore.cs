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
}
