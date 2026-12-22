using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Ranking;

/// <summary>
/// What <see cref="SourceCriteriaDecision"/> needs for one offer, read from its own raw offer only: the confirmed
/// criteria JSON of the managed source it was archived under (null for a configured source, an RSS source or one without criteria)
/// and its stored criteria check (null outcome when none).
/// </summary>
public sealed record SourceCriteriaInput(long OfferId, string? Criteria, CriteriaCheckOutcome? Outcome, string? Verdicts);

/// <summary>Reads <see cref="SourceCriteriaInput"/> rows: the offer's own <c>raw_offers.source</c> matched to <c>offer_sources.archive_key</c> (read only when a managed key is present).</summary>
public static class SourceCriteriaInputs
{
    /// <summary>The inputs of <paramref name="offerIds"/>, by offer id; the sources of an offer's duplicates are never read.</summary>
    public static async Task<Dictionary<long, SourceCriteriaInput>> ForOffersAsync(OfferDbContext context, IReadOnlyCollection<long> offerIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(offerIds);
        if (offerIds.Count == 0)
        {
            return [];
        }

        var ids = offerIds.ToList();
        var rows = await (
            from offer in context.Offers.AsNoTracking()
            where ids.Contains(offer.Id)
            join raw in context.RawOffers on offer.RawOfferId equals raw.Id
            join check in context.OfferCriteriaChecks on raw.Id equals check.RawOfferId into checks
            from check in checks.DefaultIfEmpty()
            select new
            {
                OfferId = offer.Id,
                raw.Source,
                Outcome = check == null ? null : (CriteriaCheckOutcome?)check.Outcome,
                Verdicts = check == null ? null : check.Verdicts,
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // Only managed archive keys carry the reserved prefix: runs over configured or rehearsal offers never read
        // offer_sources at all.
        var keys = rows.Select(r => r.Source).Where(IsManagedKey).Distinct().ToList();
        var criteria = keys.Count == 0
            ? []
            : await context.OfferSources.AsNoTracking()
                .Where(s => keys.Contains(s.ArchiveKey) && s.Kind != OfferSource.RssKind && s.Criteria != null)
                .ToDictionaryAsync(s => s.ArchiveKey, s => s.Criteria, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        return rows.ToDictionary(
            r => r.OfferId,
            r => new SourceCriteriaInput(r.OfferId, criteria.GetValueOrDefault(r.Source), r.Outcome, r.Verdicts));
    }

    private static bool IsManagedKey(string source) => source.StartsWith(OfferSource.ArchiveKeyPrefix, StringComparison.Ordinal);
}
