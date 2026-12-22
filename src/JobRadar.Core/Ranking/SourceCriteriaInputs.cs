using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Ranking;

/// <summary>
/// What <see cref="SourceCriteriaDecision"/> needs for one offer, read from its own raw offer only: the confirmed
/// criteria JSON of the managed source it was archived under (null for a configured source, an RSS source or one without criteria)
/// and its stored criteria check (null outcome when none).
/// </summary>
public sealed record SourceCriteriaInput(long OfferId, string? Criteria, CriteriaCheckOutcome? Outcome, string? Verdicts);

/// <summary>Reads <see cref="SourceCriteriaInput"/> rows: the offer's own <c>raw_offers.source</c> joined to <c>offer_sources.archive_key</c>.</summary>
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
        return await (
            from offer in context.Offers.AsNoTracking()
            where ids.Contains(offer.Id)
            join raw in context.RawOffers on offer.RawOfferId equals raw.Id
            join source in context.OfferSources on raw.Source equals source.ArchiveKey into sources
            from source in sources.DefaultIfEmpty()
            join check in context.OfferCriteriaChecks on raw.Id equals check.RawOfferId into checks
            from check in checks.DefaultIfEmpty()
            select new SourceCriteriaInput(
                offer.Id,
                source == null || source.Kind == OfferSource.RssKind ? null : source.Criteria,
                check == null ? null : (CriteriaCheckOutcome?)check.Outcome,
                check == null ? null : check.Verdicts))
            .ToDictionaryAsync(i => i.OfferId, cancellationToken).ConfigureAwait(false);
    }
}
