using System.Text.Json;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Digest;

/// <summary>One published digest in the archive: its id, when it was composed (UTC) and how many offers it lists.</summary>
public sealed record DigestSummary(long Id, DateTimeOffset ComposedAt, int OfferCount);

/// <summary>One CV version's display metadata; the offer and upload together identify it (and its download link).</summary>
public sealed record DigestCvVersion(long OfferId, Guid UploadId, DateTimeOffset QueuedAt, CvVersionStatus Status);

/// <summary>
/// One listed offer as the digest pages show it. <see cref="CurrentOfferData"/> is true for an item recorded before
/// snapshots existed: its offer fields are the offer's current ones and its reason and gaps were not recorded.
/// <see cref="Reason"/> and <see cref="Gaps"/> are null when not recorded or while private data is locked.
/// <see cref="Id"/> is the <c>digest_items</c> id the rating form posts to, and <see cref="Vote"/> the stored rating
/// (null when unrated), read in both guard states: ratings are not private-data guarded.
/// <see cref="CvVersions"/> is null and <see cref="CvUploadRequired"/> is false while private data is locked.
/// <see cref="OfferId"/> is the <c>offers</c> id the item points to (the application page's id).
/// <see cref="CriteriaMarks"/> are the recorded criteria marks ('uncertain: B2B', 'not checked'), read in both guard
/// states (source data, not profile data); empty when none were recorded.
/// </summary>
public sealed record DigestItemView(
    long Id,
    DigestVote? Vote,
    int Position,
    string Title,
    string? Company,
    string Url,
    IReadOnlyList<DigestSalarySnapshot> SalaryRanges,
    bool CurrentOfferData,
    string? Reason,
    IReadOnlyList<string>? Gaps,
    IReadOnlyList<DigestCvVersion>? CvVersions,
    bool CvUploadRequired,
    long OfferId)
{
    /// <summary>The criteria marks recorded for this item, in order; empty for an item without any.</summary>
    public IReadOnlyList<string> CriteriaMarks { get; init; } = [];
}

/// <summary>A digest with its items in position order; <see cref="PrivateDataLocked"/> says private fields were not read.</summary>
public sealed record DigestView(DigestSummary Digest, bool PrivateDataLocked, IReadOnlyList<DigestItemView> Items);

/// <summary>Reads published digests for the owner's pages.</summary>
public interface IDigestReader
{
    /// <summary>The newest digest (composed_at desc, then id desc), or null when none was published.</summary>
    Task<DigestView?> LatestAsync(CancellationToken cancellationToken);

    /// <summary>Every digest, newest first: only ids, dates and offer counts.</summary>
    Task<IReadOnlyList<DigestSummary>> ListAsync(CancellationToken cancellationToken);

    /// <summary>The digest <paramref name="id"/>, or null when it does not exist.</summary>
    Task<DigestView?> FindAsync(long id, CancellationToken cancellationToken);
}

/// <summary>
/// Reads digests from <c>digests</c> and <c>digest_items</c>, never from <c>offer_scores</c>. Every call evaluates the
/// <see cref="PrivateDataGuard"/>: only while it is open (and bound to the context's database) does a query select the
/// snapshot's reason and gaps or read CV version metadata and the presence of a current CV. Items recorded before the
/// snapshot (a null title) show the linked offer's current title, company, URL and salary ranges instead.
/// </summary>
public sealed class DigestReader(OfferDbContext context, PrivateDataGuard guard) : IDigestReader
{
    /// <inheritdoc />
    public async Task<DigestView?> LatestAsync(CancellationToken cancellationToken)
    {
        var digest = await Newest(context.Digests.AsNoTracking())
            .Select(d => new DigestSummary(d.Id, d.ComposedAt, d.OfferCount))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return digest is null ? null : await ViewAsync(digest, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DigestSummary>> ListAsync(CancellationToken cancellationToken) =>
        await Newest(context.Digests.AsNoTracking())
            .Select(d => new DigestSummary(d.Id, d.ComposedAt, d.OfferCount))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<DigestView?> FindAsync(long id, CancellationToken cancellationToken)
    {
        var digest = await context.Digests.AsNoTracking()
            .Where(d => d.Id == id)
            .Select(d => new DigestSummary(d.Id, d.ComposedAt, d.OfferCount))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return digest is null ? null : await ViewAsync(digest, cancellationToken).ConfigureAwait(false);
    }

    private static IQueryable<Storage.Digest> Newest(IQueryable<Storage.Digest> digests) =>
        digests.OrderByDescending(d => d.ComposedAt).ThenByDescending(d => d.Id);

    private async Task<DigestView> ViewAsync(DigestSummary digest, CancellationToken cancellationToken)
    {
        var open = IsOpenForContext();
        var items = context.DigestItems.AsNoTracking().Where(i => i.DigestId == digest.Id);
        var offers = context.Offers.AsNoTracking();
        List<Row> rows;
        if (open)
        {
            rows = await (
                from item in items
                join offer in offers on item.OfferId equals offer.Id
                orderby item.Position
                select new Row(item.Id, item.Position, item.OfferId, item.Title, item.Company, item.Url, item.SalaryRanges, offer.Title, offer.Company, offer.Url, item.CriteriaMarks)
                {
                    Reason = item.Reason,
                    Gaps = item.Gaps,
                })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // The locked projection: neither reason nor gaps is selected.
            rows = await (
                from item in items
                join offer in offers on item.OfferId equals offer.Id
                orderby item.Position
                select new Row(item.Id, item.Position, item.OfferId, item.Title, item.Company, item.Url, item.SalaryRanges, offer.Title, offer.Company, offer.Url, item.CriteriaMarks))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        var legacyOfferIds = rows.Where(r => r.Title is null).Select(r => r.OfferId).Distinct().ToList();
        var currentSalaries = legacyOfferIds.Count == 0
            ? []
            : (await context.SalaryRanges.AsNoTracking()
                .Where(r => legacyOfferIds.Contains(r.OfferId))
                .OrderBy(r => r.OfferId).ThenBy(r => r.Position)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
                .GroupBy(r => r.OfferId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<DigestSalarySnapshot>)g.Select(DigestSalarySnapshot.Of).ToList());

        var itemIds = rows.Select(r => r.Id).ToList();
        var votes = itemIds.Count == 0
            ? []
            : await context.DigestFeedback.AsNoTracking()
                .Where(f => itemIds.Contains(f.DigestItemId))
                .ToDictionaryAsync(f => f.DigestItemId, f => f.Vote, cancellationToken).ConfigureAwait(false);

        Dictionary<long, IReadOnlyList<DigestCvVersion>> versionsByOffer = [];
        if (open && rows.Count > 0)
        {
            var offerIds = rows.Select(r => r.OfferId).Distinct().ToArray();
            var versions = await context.CvVersions.AsNoTracking()
                .Where(v => offerIds.Contains(v.OfferId))
                .OrderByDescending(v => v.QueuedAt).ThenBy(v => v.UploadId)
                .Select(v => new { v.OfferId, Version = new DigestCvVersion(v.OfferId, v.UploadId, v.QueuedAt, v.Status) })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            versionsByOffer = versions.GroupBy(v => v.OfferId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<DigestCvVersion>)g.Select(v => v.Version).ToList());
        }

        var cvMissing = open && rows.Any(r => votes.GetValueOrDefault(r.Id) == DigestVote.Up && !versionsByOffer.ContainsKey(r.OfferId))
            && !await context.OwnerCvs.AnyAsync(c => c.Id == OwnerCv.SingletonId, cancellationToken).ConfigureAwait(false);

        var views = rows.Select(r =>
        {
            var current = r.Title is null;
            var vote = votes.TryGetValue(r.Id, out var storedVote) ? (DigestVote?)storedVote : null;
            var cvVersions = open ? versionsByOffer.GetValueOrDefault(r.OfferId, []) : null;
            return new DigestItemView(
                r.Id,
                vote,
                r.Position,
                r.Title ?? r.OfferTitle,
                current ? r.OfferCompany : r.Company,
                current ? r.OfferUrl : r.Url ?? string.Empty,
                current ? currentSalaries.GetValueOrDefault(r.OfferId, [])
                    : r.SalaryRanges is { } json ? DigestSalarySnapshot.FromJson(json) : [],
                current,
                open && !current ? r.Reason : null,
                open && !current ? r.Gaps?.ToList() ?? [] : null,
                cvVersions,
                cvMissing && vote == DigestVote.Up && cvVersions is { Count: 0 },
                r.OfferId)
            {
                CriteriaMarks = ReadMarks(r.CriteriaMarks),
            };
        }).ToList();
        return new DigestView(digest, !open, views);
    }

    /// <summary>The marks a <c>criteria_marks</c> JSON array of strings holds; null, or anything else, reads as none.</summary>
    private static List<string> ReadMarks(string? json)
    {
        if (json is null)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The guard, evaluated now, and bound to the database this context targets; any refusal means locked.</summary>
    private bool IsOpenForContext()
    {
        if (!guard.Evaluate().IsOpen)
        {
            return false;
        }

        try
        {
            guard.EnsureOpenFor(context);
            return true;
        }
        catch (PrivateDataLockedException)
        {
            return false;
        }
    }

    private sealed record Row(
        long Id,
        int Position,
        long OfferId,
        string? Title,
        string? Company,
        string? Url,
        string? SalaryRanges,
        string OfferTitle,
        string? OfferCompany,
        string OfferUrl,
        string? CriteriaMarks)
    {
        public string? Reason { get; init; }

        public IList<string>? Gaps { get; init; }
    }
}
