using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Material;

/// <summary>
/// Reads and writes the owner's projects and notes (<c>owner_material</c>). Every method checks the private-data
/// guard against the database the context targets before any query or write.
/// </summary>
public static class OwnerMaterialStore
{
    /// <summary>Every item (not tracked), newest updated_at first, ties by id descending.</summary>
    public static async Task<List<OwnerMaterial>> ListAsync(PrivateDataGuard guard, OfferDbContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(context);
        guard.EnsureOpenFor(context);
        return await context.OwnerMaterials.AsNoTracking()
            .OrderByDescending(m => m.UpdatedAt).ThenByDescending(m => m.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The stored row (not tracked), or null when no row has that id.</summary>
    public static async Task<OwnerMaterial?> FindAsync(PrivateDataGuard guard, OfferDbContext context, long id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(context);
        guard.EnsureOpenFor(context);
        return await context.OwnerMaterials.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds an item when <paramref name="id"/> is null, or updates the row with that id (validated and normalized by
    /// <see cref="OwnerMaterial"/>). Returns the saved row, or null when no row has that id; nothing is written then.
    /// </summary>
    public static async Task<OwnerMaterial?> SaveAsync(
        PrivateDataGuard guard, OfferDbContext context, long? id, OwnerMaterialKind kind, string title, string body, DateTimeOffset savedAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(context);
        guard.EnsureOpenFor(context);
        OwnerMaterial row;
        if (id is { } existing)
        {
            var stored = await context.OwnerMaterials.SingleOrDefaultAsync(m => m.Id == existing, cancellationToken).ConfigureAwait(false);
            if (stored is null)
            {
                return null;
            }

            stored.Update(kind, title, body, savedAt);
            row = stored;
        }
        else
        {
            row = OwnerMaterial.Create(kind, title, body, savedAt);
            context.OwnerMaterials.Add(row);
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }

    /// <summary>Deletes the row with that id. Returns true when a row was deleted, false when none had that id.</summary>
    public static async Task<bool> DeleteAsync(PrivateDataGuard guard, OfferDbContext context, long id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(context);
        guard.EnsureOpenFor(context);
        var row = await context.OwnerMaterials.SingleOrDefaultAsync(m => m.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        context.OwnerMaterials.Remove(row);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}
