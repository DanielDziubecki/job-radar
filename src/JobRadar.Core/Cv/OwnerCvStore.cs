using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Cv;

/// <summary>What /cv shows of the stored CV: never its bytes or text.</summary>
public sealed record OwnerCvSummary(string FileName, CvContentType ContentType, long SizeBytes, DateTimeOffset UploadedAt);

/// <summary>Reads and replaces the one <c>owner_cv</c> row, each time after <see cref="PrivateDataGuard.EnsureOpenFor"/>.</summary>
public static class OwnerCvStore
{
    /// <summary>The stored CV's name, type, size and date, or null when there is none. Throws when the guard is closed.</summary>
    public static Task<OwnerCvSummary?> FindSummaryAsync(OfferDbContext context, PrivateDataGuard guard, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(guard);
        guard.EnsureOpenFor(context);
        return context.OwnerCvs.AsNoTracking()
            .Where(c => c.Id == OwnerCv.SingletonId)
            .Select(c => new OwnerCvSummary(c.FileName, c.ContentType, c.SizeBytes, c.UploadedAt))
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Stores an extracted upload as the one row, replacing every column of the previous CV, and returns the stored
    /// upload time. Throws <see cref="PrivateDataLockedException"/> when the guard is closed.
    /// </summary>
    public static async Task<DateTimeOffset> SaveAsync(
        OfferDbContext context,
        PrivateDataGuard guard,
        byte[] content,
        string fileName,
        CvContentType type,
        string text,
        DateTimeOffset uploadedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(guard);
        guard.EnsureOpenFor(context);
        var row = await context.OwnerCvs.SingleOrDefaultAsync(c => c.Id == OwnerCv.SingletonId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            row = OwnerCv.Create(content, fileName, type, text, uploadedAt);
            context.OwnerCvs.Add(row);
        }
        else
        {
            row.Replace(content, fileName, type, text, uploadedAt);
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return row.UploadedAt;
    }
}
