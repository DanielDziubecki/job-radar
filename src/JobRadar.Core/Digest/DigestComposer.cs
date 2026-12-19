using System.Data;
using JobRadar.Core.Deduplication;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Digest;

/// <summary>
/// Composes one digest of the best offers not shown before and records it. Runs must not overlap: the caller that
/// schedules it (the daily pipeline) runs it one at a time.
/// </summary>
public interface IDigestComposer
{
    /// <summary>Selects, renders and records a digest; an empty digest is recorded too.</summary>
    Task<ComposedDigest> ComposeAsync(CancellationToken cancellationToken);
}

/// <summary>One listed offer: its <c>digest_items</c> id (which its feedback tokens carry), offer, position from 1 and score.</summary>
public sealed record ComposedDigestItem(long DigestItemId, long OfferId, int Position, int Score);

/// <summary>A composed and recorded digest: its id, its items in order, and the HTML and plain-text bodies.</summary>
public sealed record ComposedDigest(
    long DigestId,
    DateTimeOffset ComposedAt,
    string ProfileVersion,
    IReadOnlyList<ComposedDigestItem> Items,
    string HtmlBody,
    string TextBody);

/// <summary>
/// Picks qualifying canonical offers (<see cref="DedupGroupQueries.CanonicalOffers"/>) with a Succeeded
/// <c>offer_scores</c> row for the current profile version whose content hash equals the raw offer's current one,
/// and whose dedup group has no member in an earlier digest. Takes the top <see cref="DigestOptions.MaxOffers"/>
/// by score (ties: lowest <c>offers.id</c>), records the digest and its items in one transaction, and renders both
/// bodies with signed 👍/👎 links (<see cref="DigestLinkToken"/>). Logs carry only the digest id and counts. While the
/// private-data guard is closed it throws <see cref="PrivateDataLockedException"/> before any profile or database access.
/// </summary>
public sealed partial class DigestComposer(
    PrivateDataGuard guard,
    IServiceScopeFactory scopes,
    IProfileProvider profileProvider,
    ProfileFile profileFile,
    IOptions<DigestOptions> options,
    TimeProvider timeProvider,
    ILogger<DigestComposer> logger) : IDigestComposer
{
    /// <inheritdoc />
    public async Task<ComposedDigest> ComposeAsync(CancellationToken cancellationToken)
    {
        guard.EnsureOpen();
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.LinkSigningKey))
        {
            throw new DigestNotConfiguredException(DigestOptions.LinkSigningKeySetting);
        }

        if (string.IsNullOrWhiteSpace(settings.FeedbackBaseUrl))
        {
            throw new DigestNotConfiguredException(DigestOptions.FeedbackBaseUrlSetting);
        }

        _ = profileProvider.GetProfile();
        var profileVersion = profileFile.Sha256
            ?? throw new ProfileLoadException(profileFile.Options.Path, FileProfileProvider.NotConfiguredReason);

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            guard.EnsureOpenFor(context);
            var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var selected = await SelectAsync(context, profileVersion, settings.MaxOffers, cancellationToken).ConfigureAwait(false);
                var ids = selected.Select(s => s.OfferId).ToList();
                var offers = await context.Offers.AsNoTracking()
                    .Include(o => o.SalaryRanges)
                    .Where(o => ids.Contains(o.Id))
                    .ToDictionaryAsync(o => o.Id, cancellationToken).ConfigureAwait(false);

                // Postgres keeps microseconds; the result reports the time exactly as stored.
                var now = timeProvider.GetUtcNow().ToUniversalTime();
                var composedAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
                var digest = new Storage.Digest(composedAt, profileVersion);
                var items = selected.Select(s => digest.Add(s.OfferId, s.Score)).ToList();
                context.Digests.Add(digest);
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                var entries = items
                    .Select((item, index) => new DigestEntry(
                        item,
                        offers[item.OfferId],
                        selected[index].Reason,
                        selected[index].Gaps,
                        Link(settings, item.Id, DigestVote.Up),
                        Link(settings, item.Id, DigestVote.Down)))
                    .ToList();
                var html = DigestRenderer.Html(entries);
                var text = DigestRenderer.Text(entries);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                LogComposed(logger, digest.Id, digest.OfferCount);
                return new ComposedDigest(
                    digest.Id,
                    digest.ComposedAt,
                    profileVersion,
                    items.Select(i => new ComposedDigestItem(i.Id, i.OfferId, i.Position, i.Score)).ToList(),
                    html,
                    text);
            }
        }
    }

    private static async Task<List<Selected>> SelectAsync(OfferDbContext context, string profileVersion, int maxOffers, CancellationToken cancellationToken)
    {
        var rows = await (
            from offer in DedupGroupQueries.CanonicalOffers(context)
            join raw in context.RawOffers on offer.RawOfferId equals raw.Id
            join score in context.OfferScores on offer.Id equals score.OfferId
            where score.ProfileVersion == profileVersion
                && score.Status == ScoreStatus.Succeeded
                && score.ContentHash == raw.ContentHash
                && !context.DigestItems.Any(shown => context.Offers.Any(member =>
                    member.Id == shown.OfferId && member.DedupGroupId == offer.DedupGroupId))
            orderby score.Score descending, offer.Id
            select new { offer.Id, score.Score, score.Reason, score.Gaps })
            .Take(maxOffers)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows
            .Select(r => new Selected(r.Id, r.Score ?? 0, r.Reason ?? string.Empty, r.Gaps?.ToList() ?? []))
            .ToList();
    }

    private static string Link(DigestOptions settings, long digestItemId, DigestVote vote) =>
        $"{settings.FeedbackBaseUrl}?token={DigestLinkToken.Create(settings.LinkSigningKey ?? string.Empty, digestItemId, vote)}";

    private sealed record Selected(long OfferId, int Score, string Reason, IReadOnlyList<string> Gaps);

    [LoggerMessage(Level = LogLevel.Information, Message = "Digest {DigestId} composed: {OfferCount} offers listed")]
    private static partial void LogComposed(ILogger logger, long digestId, int offerCount);
}

/// <summary>One offer as the renderer needs it: the stored item, the offer, its reason and gaps, and both links.</summary>
internal sealed record DigestEntry(DigestItem Item, Offer Offer, string Reason, IReadOnlyList<string> Gaps, string UpLink, string DownLink);
