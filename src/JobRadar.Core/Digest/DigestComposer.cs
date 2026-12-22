using System.Data;
using System.Text.Json;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Ranking;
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
    /// <summary>
    /// Selects, renders and records a digest for <paramref name="profile"/>, the run's one snapshot; an empty digest is
    /// recorded too.
    /// </summary>
    Task<ComposedDigest> ComposeAsync(ProfileSnapshot profile, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="ComposeAsync(ProfileSnapshot, CancellationToken)"/>, selecting only offers of the rehearsal batch
    /// <paramref name="batch"/> (<see cref="Pipeline.RehearsalBatch"/>) when it is not null.
    /// </summary>
    Task<ComposedDigest> ComposeAsync(ProfileSnapshot profile, string? batch, CancellationToken cancellationToken);

    /// <summary>
    /// The offer ids a digest composed now would list, in order (restricted to <paramref name="batch"/> when it is not
    /// null), without writing any row: the offers stay eligible for a later publication.
    /// </summary>
    Task<IReadOnlyList<long>> PreviewAsync(ProfileSnapshot profile, string? batch, CancellationToken cancellationToken);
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
    string TextBody)
{
    /// <summary>When the digest was published: the clock read right after its transaction committed.</summary>
    public DateTimeOffset PublishedAt { get; init; } = ComposedAt;
}

/// <summary>
/// Picks the pre-score candidates (<see cref="PreScoreCandidates.Of"/>: canonical, extracted for the current content,
/// dedup group never in a published digest) with a Succeeded <c>offer_scores</c> row for the snapshot's profile version
/// whose content hash equals the raw offer's current one. Takes the top <see cref="DigestOptions.MaxOffers"/>
/// by score (ties: lowest <c>offers.id</c>), records the digest and its items (with each item's immutable snapshot of
/// title, company, URL, salary ranges, reason and gaps) in one transaction, and renders both bodies. The bodies carry
/// signed 👍/👎 links (<see cref="DigestLinkToken"/>) only when <see cref="DigestOptions.LinkSigningKey"/> and
/// <see cref="DigestOptions.FeedbackBaseUrl"/> are both set. A rehearsal batch id restricts the selection to that batch's
/// offers (raw source <see cref="Pipeline.RehearsalBatch.SourceName"/>, external id prefixed with the id), and a selection
/// without one leaves every rehearsal offer out; a preview
/// selects the same way and writes nothing. Logs carry only the digest id and counts. While the
/// private-data guard is closed it throws <see cref="PrivateDataLockedException"/> before any database access.
/// </summary>
public sealed partial class DigestComposer(
    PrivateDataGuard guard,
    IServiceScopeFactory scopes,
    IOptions<DigestOptions> options,
    TimeProvider timeProvider,
    ILogger<DigestComposer> logger) : IDigestComposer
{
    /// <inheritdoc />
    public Task<ComposedDigest> ComposeAsync(ProfileSnapshot profile, CancellationToken cancellationToken) =>
        ComposeAsync(profile, batch: null, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> PreviewAsync(ProfileSnapshot profile, string? batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        guard.EnsureOpen();
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            guard.EnsureOpenFor(context);
            var selected = await SelectAsync(context, profile.Version, options.Value.MaxOffers, batch, cancellationToken).ConfigureAwait(false);
            LogPreviewed(logger, selected.Count);
            return selected.Select(s => s.OfferId).ToList();
        }
    }

    /// <inheritdoc />
    public async Task<ComposedDigest> ComposeAsync(ProfileSnapshot profile, string? batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        guard.EnsureOpen();
        var settings = options.Value;
        // Feedback links are optional: both settings set gives signed 👍/👎 links, otherwise the bodies have none.
        var withLinks = !string.IsNullOrWhiteSpace(settings.LinkSigningKey) && !string.IsNullOrWhiteSpace(settings.FeedbackBaseUrl);
        var profileVersion = profile.Version;

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            guard.EnsureOpenFor(context);
            var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var selected = await SelectAsync(context, profileVersion, settings.MaxOffers, batch, cancellationToken).ConfigureAwait(false);
                var ids = selected.Select(s => s.OfferId).ToList();
                var offers = await context.Offers.AsNoTracking()
                    .Include(o => o.SalaryRanges)
                    .Where(o => ids.Contains(o.Id))
                    .ToDictionaryAsync(o => o.Id, cancellationToken).ConfigureAwait(false);
                var criteria = await SourceCriteriaInputs.ForOffersAsync(context, ids, cancellationToken).ConfigureAwait(false);

                // Postgres keeps microseconds; the result reports the time exactly as stored.
                var now = timeProvider.GetUtcNow().ToUniversalTime();
                var composedAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
                var digest = new Storage.Digest(composedAt, profileVersion);
                // The snapshot of what each item shows, written with the digest row in this transaction and never updated.
                var snapshots = selected.Select(s => Snapshot(offers[s.OfferId], s)).ToList();
                var items = selected.Select((s, index) => digest.Add(s.OfferId, s.Score, snapshots[index], Marks(offers[s.OfferId], criteria))).ToList();
                context.Digests.Add(digest);
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                var entries = items
                    .Select((item, index) => new DigestEntry(
                        item.Position,
                        snapshots[index],
                        withLinks ? Link(settings, item.Id, DigestVote.Up) : null,
                        withLinks ? Link(settings, item.Id, DigestVote.Down) : null))
                    .ToList();
                var html = DigestRenderer.Html(entries);
                var text = DigestRenderer.Text(entries);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                // Publication is the commit: the digest is readable in the app from this instant.
                var publishedAt = timeProvider.GetUtcNow();

                LogComposed(logger, digest.Id, digest.OfferCount);
                return new ComposedDigest(
                    digest.Id,
                    digest.ComposedAt,
                    profileVersion,
                    items.Select(i => new ComposedDigestItem(i.Id, i.OfferId, i.Position, i.Score)).ToList(),
                    html,
                    text)
                {
                    PublishedAt = publishedAt,
                };
            }
        }
    }

    private static async Task<List<Selected>> SelectAsync(OfferDbContext context, string profileVersion, int maxOffers, string? batch, CancellationToken cancellationToken)
    {
        // Unscoped runs (the scheduler's) never take rehearsal offers: a batch is published only by naming it, so a
        // previewed batch stays eligible whatever runs in between.
        var raws = batch is null
            ? context.RawOffers.Where(r => r.Source != Pipeline.RehearsalBatch.SourceName)
            : context.RawOffers.Where(r => r.Source == Pipeline.RehearsalBatch.SourceName && r.ExternalId.StartsWith(Pipeline.RehearsalBatch.ExternalIdPrefix(batch)));
        var rows = await (
            from offer in PreScoreCandidates.Of(context)
            join raw in raws on offer.RawOfferId equals raw.Id
            join score in context.OfferScores on offer.Id equals score.OfferId
            where score.ProfileVersion == profileVersion
                && score.Status == ScoreStatus.Succeeded
                && score.ContentHash == raw.ContentHash
            orderby score.Score descending, offer.Id
            select new { offer.Id, score.Score, score.Reason, score.Gaps })
            .Take(maxOffers)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows
            .Select(r => new Selected(r.Id, r.Score ?? 0, r.Reason ?? string.Empty, r.Gaps?.ToList() ?? []))
            .ToList();
    }

    private static DigestItemSnapshot Snapshot(Offer offer, Selected selected) => new(
        offer.Title,
        offer.Company,
        offer.Url,
        offer.SalaryRanges.OrderBy(r => r.Position).Select(DigestSalarySnapshot.Of).ToList(),
        selected.Reason,
        selected.Gaps);

    /// <summary>
    /// The item's criteria marks as a JSON array of strings, from its own raw offer's source criteria and check
    /// (<see cref="SourceCriteriaDecision"/>); an empty array when there are none.
    /// </summary>
    private static string Marks(Offer offer, Dictionary<long, SourceCriteriaInput> criteria)
    {
        var marks = criteria.TryGetValue(offer.Id, out var input)
            ? SourceCriteriaDecision.EvaluateStored(offer.SalaryRanges, input.Criteria, input.Outcome, input.Verdicts).Marks
            : [];
        return JsonSerializer.Serialize(marks);
    }

    private static string Link(DigestOptions settings, long digestItemId, DigestVote vote) =>
        $"{settings.FeedbackBaseUrl}?token={DigestLinkToken.Create(settings.LinkSigningKey ?? string.Empty, digestItemId, vote)}";

    private sealed record Selected(long OfferId, int Score, string Reason, IReadOnlyList<string> Gaps);

    [LoggerMessage(Level = LogLevel.Information, Message = "Digest previewed: {OfferCount} offers would be listed; nothing recorded")]
    private static partial void LogPreviewed(ILogger logger, int offerCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Digest {DigestId} composed: {OfferCount} offers listed")]
    private static partial void LogComposed(ILogger logger, long digestId, int offerCount);
}

/// <summary>One offer as the renderer needs it: its position, the item's snapshot, and both links (null when links are off).</summary>
internal sealed record DigestEntry(int Position, DigestItemSnapshot Snapshot, string? UpLink, string? DownLink);
