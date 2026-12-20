using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Core.Deduplication;

/// <summary>
/// Deduplication: groups offers by exact keys (pass 1) and embedding similarity (pass 2). Runs must not overlap
/// with each other or with extraction; the caller that schedules it (the daily pipeline) runs them one at a time.
/// </summary>
public interface IDeduplicationJob
{
    /// <summary>
    /// Assigns a <see cref="Offer.DedupGroupId"/> to every offer from its current keys and embeddings; returns the
    /// run's counts. Throws <see cref="LlmNotConfiguredException"/> when an offer needs embedding and the embedding
    /// model is blank, and rethrows a failed embedding call; in both cases no group id changes. When a representative
    /// has no current embedding at write time (its offer changed during the run), the attempt writes nothing and the
    /// run retries from a fresh read, up to <see cref="DeduplicationJob.MaxSnapshotAttempts"/> attempts in all; after
    /// the last one it throws <see cref="InvalidOperationException"/> with no group id changed. Embedding batches
    /// already committed are kept in every failure case.
    /// </summary>
    Task<DeduplicationRunSummary> RunAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The outcome of one run. <see cref="OffersAssigned"/> counts offers whose group id changed (from null too);
/// <see cref="GroupsCreated"/> counts fresh group ids; <see cref="GroupsMerged"/> counts ids held at the start
/// that no offer holds after the run; <see cref="GroupsSplit"/> counts ids whose holders at the start now span
/// more than one group. <see cref="TotalCostUsd"/> sums the cost every embedding call of the run reported
/// (<see cref="LlmUsage.CostKey"/>); calls without one add nothing.
/// </summary>
public sealed record DeduplicationRunSummary(int OffersAssigned, int GroupsCreated, int GroupsMerged, int GroupsSplit)
{
    /// <summary>The summed reported embedding cost of the run, in USD; 0 when nothing was embedded or reported.</summary>
    public decimal TotalCostUsd { get; init; }

    /// <summary>
    /// The representatives whose canonical text is over <c>Llm:Limits:Embeddings:MaxInputTokens</c> UTF-8 bytes in the
    /// attempt that wrote: never embedded and left out of similarity (a cached vector is kept but not used); they are
    /// still grouped by exact keys.
    /// </summary>
    public int OffersTooLargeToEmbed { get; init; }
}

/// <summary>
/// Pass 1 links two offers when they share the normalized URL or the company/title/locations key
/// (<see cref="ExactDedupKeys"/>); links are transitive. Pass 2 embeds each pass-1 component once, through its
/// representative (the lowest offer id), and links two representatives whose raw offers were fetched at most
/// <see cref="DeduplicationSimilarityOptions.WindowDays"/> days apart and whose cosine similarity reaches
/// <see cref="DeduplicationSimilarityOptions.Threshold"/>. Vectors are stored in <c>offer_embeddings</c> with the
/// model id and the hash of the embedded text, and are compared only while both match the pinned model and the
/// current text; any other row is embedded again. Each connected component becomes one group. A group id held at
/// the start is kept by the component that holds its anchor, the lowest offer id carrying it at the start; a
/// component holding several anchors keeps the id with the lowest anchor (a merge), and a component holding none
/// gets a fresh id. Embeddings are committed per batch; the group ids are written in one transaction after all
/// embedding calls succeeded, and only changed rows are updated. If that write transaction's read finds a
/// representative without a current embedding (an offer changed or arrived while the run was embedding), the attempt
/// writes nothing and the run reads, embeds and plans again, up to <see cref="MaxSnapshotAttempts"/> attempts; the
/// reported cost and embedded count cover every attempt, the other counts the attempt that wrote. Logs and spans
/// carry counts only, never offer text. Embedding calls hold at most <c>Llm:Limits:Embeddings:MaxBatchSize</c> inputs. A
/// representative whose canonical text is over <c>Llm:Limits:Embeddings:MaxInputTokens</c> UTF-8 bytes is never sent
/// (nothing is truncated) and takes no part in pass 2, even with a cached vector, which is kept; it does not count as
/// lacking a current embedding, and is counted in <see cref="DeduplicationRunSummary.OffersTooLargeToEmbed"/>.
/// </summary>
public sealed partial class DeduplicationJob(
    IServiceScopeFactory scopes,
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    LlmOptions llmOptions,
    IOptions<DeduplicationOptions> options,
    TimeProvider timeProvider,
    ILogger<DeduplicationJob> logger) : IDeduplicationJob
{
    /// <summary>The name of the run's span.</summary>
    public const string SpanName = "deduplication.run";

    /// <summary>
    /// How many times one run reads, embeds and plans (the first attempt included) before it gives up because a
    /// representative has no current embedding at write time.
    /// </summary>
    public const int MaxSnapshotAttempts = 3;

    /// <summary>The longest description part of the canonical text, in characters.</summary>
    public const int MaxDescriptionLength = 1000;

    /// <inheritdoc />
    public async Task<DeduplicationRunSummary> RunAsync(CancellationToken cancellationToken)
    {
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        var similarity = options.Value.Similarity;
        var model = llmOptions.EmbeddingModel;
        var limits = llmOptions.EmbeddingLimits();
        DeduplicationRunSummary? summary = null;
        var embeddedCount = 0;
        var costUsd = 0m;
        var stale = 0;
        var tooLarge = 0;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            for (var attempt = 1; attempt <= MaxSnapshotAttempts && summary is null; attempt++)
            {
                // Phase 1: read, and find the representatives without a current embedding.
                var snapshot = await LoadAsync(context, limits.MaxInputTokens, cancellationToken).ConfigureAwait(false);
                var due = Representatives(snapshot.Offers)
                    .Select(i => snapshot.Offers[i])
                    .Where(o => !o.TooLarge && !IsCurrent(snapshot.Embeddings, o, model))
                    .ToList();

                // Phase 2: embed them in batches, committing each batch's rows on its own.
                var embedded = await EmbedAsync(context, due, model, limits.MaxBatchSize, cancellationToken).ConfigureAwait(false);
                embeddedCount += embedded.Count;
                costUsd += embedded.CostUsd;

                // Phase 3: plan exact and similarity links and write the group ids in one transaction. A representative
                // without a current embedding in this snapshot (its text changed, or it is new, since phase 1) would
                // be left out of pass 2 and could split a similarity group, so the attempt writes nothing and retries.
                var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    var current = await LoadAsync(context, limits.MaxInputTokens, cancellationToken).ConfigureAwait(false);
                    var representatives = Representatives(current.Offers);
                    tooLarge = representatives.Count(i => current.Offers[i].TooLarge);
                    stale = representatives.Count(i => !current.Offers[i].TooLarge && !IsCurrent(current.Embeddings, current.Offers[i], model));
                    if (stale > 0)
                    {
                        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    var plan = Plan(current, model, similarity, cancellationToken);
                    foreach (var (groupId, ids) in plan.Writes)
                    {
                        await context.Offers.Where(o => ids.Contains(o.Id))
                            .ExecuteUpdateAsync(set => set.SetProperty(o => o.DedupGroupId, groupId), cancellationToken)
                            .ConfigureAwait(false);
                    }

                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    summary = plan.Summary;
                }
            }
        }

        activity?.SetTag("jobradar.deduplication.offers_embedded", embeddedCount);
        if (summary is null)
        {
            throw new InvalidOperationException(
                $"Deduplication wrote no group ids: {stale} representatives still had no current embedding after {MaxSnapshotAttempts} attempts "
                + $"({embeddedCount} offers embedded); offers changed while the run was embedding.");
        }

        summary = summary with { TotalCostUsd = costUsd, OffersTooLargeToEmbed = tooLarge };
        activity?.SetTag("jobradar.deduplication.offers_too_large_to_embed", tooLarge);
        activity?.SetTag("jobradar.deduplication.offers_assigned", summary.OffersAssigned);
        activity?.SetTag("jobradar.deduplication.groups_created", summary.GroupsCreated);
        activity?.SetTag("jobradar.deduplication.groups_merged", summary.GroupsMerged);
        activity?.SetTag("jobradar.deduplication.groups_split", summary.GroupsSplit);
        LogRunSummary(logger, summary.OffersAssigned, summary.GroupsCreated, summary.GroupsMerged, summary.GroupsSplit, embeddedCount, tooLarge, summary.TotalCostUsd);
        return summary;
    }

    /// <summary>
    /// The canonical text embedded for an offer: labelled lines for the title, company, required skills and a
    /// description, each with whitespace collapsed. The description is the payload's string <c>content</c> field
    /// when the payload is a JSON object that has one, otherwise the whole payload, cut to
    /// <see cref="MaxDescriptionLength"/> characters.
    /// </summary>
    public static string CanonicalText(string title, string? company, IEnumerable<string> requiredSkills, string payload)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(requiredSkills);
        ArgumentNullException.ThrowIfNull(payload);
        var description = Collapse(Description(payload));
        if (description.Length > MaxDescriptionLength)
        {
            var cut = MaxDescriptionLength;
            if (char.IsHighSurrogate(description[cut - 1]))
            {
                cut--;
            }

            description = description[..cut].TrimEnd();
        }

        return new StringBuilder()
            .Append("Title: ").Append(Collapse(title)).Append('\n')
            .Append("Company: ").Append(Collapse(company ?? string.Empty)).Append('\n')
            .Append("Skills: ").AppendJoin(", ", requiredSkills.Select(Collapse)).Append('\n')
            .Append("Description: ").Append(description)
            .ToString();
    }

    // Shared with the hybrid retriever's snippet (#127): the description rule of the canonical text.
    internal static string Description(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.String)
            {
                return content.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Not JSON: the whole payload is the description.
        }
        catch (InvalidOperationException)
        {
            // Valid JSON whose content string can't be decoded (e.g. an unpaired surrogate escape): the whole
            // payload is the description, so one malformed offer never stops the run.
        }

        return payload;
    }

    internal static string Collapse(string value) => Whitespace().Replace(value, " ").Trim();

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static bool IsCurrent(Dictionary<long, StoredEmbedding> stored, OfferRow offer, string? model) =>
        model is not null
        && stored.TryGetValue(offer.Id, out var row)
        && row.Model == model
        && row.TextHash == offer.TextHash;

    /// <summary>
    /// Reads every offer (ascending id) with its raw offer's fetch time, text hash and whether its text is over
    /// <paramref name="maxInputBytes"/> UTF-8 bytes, and every stored embedding.
    /// </summary>
    private static async Task<Snapshot> LoadAsync(OfferDbContext context, int maxInputBytes, CancellationToken cancellationToken)
    {
        var rows = await (
                from o in context.Offers.AsNoTracking()
                join r in context.RawOffers.AsNoTracking() on o.RawOfferId equals r.Id
                orderby o.Id
                select new { o.Id, o.Url, o.Company, o.Title, o.Locations, o.RequiredSkills, o.DedupGroupId, r.FetchedAt, r.Payload })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var offers = rows.Select(r =>
            {
                var text = CanonicalText(r.Title, r.Company, r.RequiredSkills, r.Payload);
                return new OfferRow(
                    r.Id, r.Url, r.Company, r.Title, r.Locations, r.DedupGroupId, r.FetchedAt, text, Hash(text), Encoding.UTF8.GetByteCount(text) > maxInputBytes);
            })
            .ToList();
        var stored = await context.OfferEmbeddings.AsNoTracking()
            .Select(e => new StoredEmbedding(e.OfferId, e.Model, e.TextHash, e.Vector))
            .ToDictionaryAsync(e => e.OfferId, cancellationToken).ConfigureAwait(false);
        return new Snapshot(offers, stored);
    }

    /// <summary>
    /// Embeds <paramref name="due"/> (ascending id) in batches of at most <paramref name="batchSize"/>; returns how many
    /// offers were embedded and the reported cost.
    /// </summary>
    private async Task<Embedded> EmbedAsync(OfferDbContext context, List<OfferRow> due, string? model, int batchSize, CancellationToken cancellationToken)
    {
        if (due.Count == 0)
        {
            return new Embedded(0, 0m);
        }

        if (model is null)
        {
            throw new LlmNotConfiguredException(LlmOptions.EmbeddingModelSetting, "is blank");
        }

        var embedded = 0;
        var cost = 0m;
        foreach (var batch in due.Chunk(batchSize))
        {
            // Offer text is public board data, so the call does not carry the profile-data (ZDR) marker.
            var vectors = await embeddings.GenerateAsync(batch.Select(o => o.Text), null, cancellationToken).ConfigureAwait(false);
            if (vectors.Count != batch.Length)
            {
                throw new InvalidOperationException($"The embedding generator returned {vectors.Count} vectors for {batch.Length} inputs.");
            }

            cost += ReportedCost(vectors);

            var ids = batch.Select(o => o.Id).ToList();
            var existing = await context.OfferEmbeddings.Where(e => ids.Contains(e.OfferId))
                .ToDictionaryAsync(e => e.OfferId, cancellationToken).ConfigureAwait(false);
            var now = timeProvider.GetUtcNow();
            for (var i = 0; i < batch.Length; i++)
            {
                var vector = vectors[i].Vector.ToArray();
                if (existing.TryGetValue(batch[i].Id, out var row))
                {
                    row.Replace(model, batch[i].TextHash, vector, now);
                }
                else
                {
                    context.OfferEmbeddings.Add(new OfferEmbedding(batch[i].Id, model, batch[i].TextHash, vector, now));
                }
            }

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            context.ChangeTracker.Clear();
            embedded += batch.Length;
        }

        return new Embedded(embedded, cost);
    }

    /// <summary>The cost an embedding call reported under <see cref="LlmUsage.CostKey"/>, or 0 when it reported none.</summary>
    private static decimal ReportedCost(GeneratedEmbeddings<Embedding<float>> result)
    {
        if (result.AdditionalProperties is null || !result.AdditionalProperties.TryGetValue(LlmUsage.CostKey, out var value))
        {
            return 0m;
        }

        return value switch
        {
            double d when double.IsFinite(d) && Math.Abs(d) < 1e15 => (decimal)d,
            decimal m => m,
            _ => 0m,
        };
    }

    /// <summary>The index of each pass-1 component's representative (its lowest offer id), in ascending order.</summary>
    private static List<int> Representatives(List<OfferRow> offers)
    {
        var parent = ExactComponents(offers);
        return Enumerable.Range(0, offers.Count).Where(i => Find(parent, i) == i).ToList();
    }

    /// <summary>Union-find over the exact keys; each root is the lowest index of its component.</summary>
    private static int[] ExactComponents(List<OfferRow> offers)
    {
        var parent = Enumerable.Range(0, offers.Count).ToArray();
        var byUrl = new Dictionary<string, int>(StringComparer.Ordinal);
        var byText = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < offers.Count; i++)
        {
            Link(parent, byUrl, ExactDedupKeys.NormalizeUrl(offers[i].Url), i);
            if (ExactDedupKeys.TextKey(offers[i].Company, offers[i].Title, offers[i].Locations) is { } textKey)
            {
                Link(parent, byText, textKey, i);
            }
        }

        return parent;
    }

    /// <summary>
    /// Cosine similarity of two vectors, or null when they can't be compared: either is empty or all zeros, or
    /// their dimensions differ.
    /// </summary>
    private static double? Cosine(IList<float> a, IList<float> b)
    {
        if (a.Count == 0 || a.Count != b.Count)
        {
            return null;
        }

        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Count; i++)
        {
            dot += (double)a[i] * b[i];
            normA += (double)a[i] * a[i];
            normB += (double)b[i] * b[i];
        }

        // One square root of the product keeps identical vectors at exactly 1 (sqrt(d * d) == d), so Threshold = 1
        // still links them; the clamp absorbs any remaining rounding above 1.
        return normA == 0 || normB == 0 ? null : Math.Min(1d, dot / Math.Sqrt(normA * normB));
    }

    /// <summary>Computes the group of every offer (given in ascending id order) and the writes and counts of the run.</summary>
    private static RunPlan Plan(Snapshot snapshot, string? model, DeduplicationSimilarityOptions similarity, CancellationToken cancellationToken)
    {
        var offers = snapshot.Offers;
        var parent = ExactComponents(offers);

        // Pass 2: link representatives with a current embedding whose fetch times fall within the window. They are
        // scanned in fetch-time order, so each inner scan stops at the first one outside the window and only pairs
        // within the window are compared. Links are unions, so the scan order does not change the components, and
        // the anchor rules below still work in ascending id order.
        var window = TimeSpan.FromDays(similarity.WindowDays);
        var representatives = Enumerable.Range(0, offers.Count)
            .Where(i => Find(parent, i) == i && !offers[i].TooLarge && IsCurrent(snapshot.Embeddings, offers[i], model))
            .OrderBy(i => offers[i].FetchedAt)
            .ThenBy(i => i)
            .ToList();
        for (var x = 0; x < representatives.Count; x++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var a = representatives[x];
            for (var y = x + 1; y < representatives.Count; y++)
            {
                var b = representatives[y];
                if (offers[b].FetchedAt - offers[a].FetchedAt > window)
                {
                    break;
                }

                if (Cosine(snapshot.Embeddings[offers[a].Id].Vector, snapshot.Embeddings[offers[b].Id].Vector) is { } cosine
                    && cosine >= similarity.Threshold)
                {
                    Union(parent, a, b);
                }
            }
        }

        // Each stored id's anchor is the lowest offer id holding it at the start; offers are in ascending id order.
        var anchors = new Dictionary<Guid, int>();
        for (var i = 0; i < offers.Count; i++)
        {
            if (offers[i].GroupId is { } id)
            {
                anchors.TryAdd(id, i);
            }
        }

        // Components in ascending order of their lowest offer id; each keeps the id whose anchor it holds with the lowest anchor.
        var keptByRoot = new Dictionary<int, Guid>();
        foreach (var (id, anchor) in anchors.OrderBy(a => a.Value))
        {
            keptByRoot.TryAdd(Find(parent, anchor), id);
        }

        var assigned = new Guid[offers.Count];
        var groupByRoot = new Dictionary<int, Guid>();
        var created = 0;
        for (var i = 0; i < offers.Count; i++)
        {
            var root = Find(parent, i);
            if (!groupByRoot.TryGetValue(root, out var groupId))
            {
                if (!keptByRoot.TryGetValue(root, out groupId))
                {
                    groupId = Guid.NewGuid();
                    created++;
                }

                groupByRoot[root] = groupId;
            }

            assigned[i] = groupId;
        }

        var writes = new Dictionary<Guid, List<long>>();
        var assignedCount = 0;
        var groupsAfterById = new Dictionary<Guid, HashSet<Guid>>();
        for (var i = 0; i < offers.Count; i++)
        {
            if (offers[i].GroupId is { } before)
            {
                if (!groupsAfterById.TryGetValue(before, out var after))
                {
                    groupsAfterById[before] = after = [];
                }

                after.Add(assigned[i]);
            }

            if (offers[i].GroupId != assigned[i])
            {
                assignedCount++;
                if (!writes.TryGetValue(assigned[i], out var ids))
                {
                    writes[assigned[i]] = ids = [];
                }

                ids.Add(offers[i].Id);
            }
        }

        var stillHeld = assigned.ToHashSet();
        var merged = anchors.Keys.Count(id => !stillHeld.Contains(id));
        var split = groupsAfterById.Values.Count(after => after.Count > 1);
        return new RunPlan(writes, new DeduplicationRunSummary(assignedCount, created, merged, split));
    }

    private static void Link(int[] parent, Dictionary<string, int> firstByKey, string key, int index)
    {
        if (firstByKey.TryGetValue(key, out var first))
        {
            Union(parent, first, index);
        }
        else
        {
            firstByKey[key] = index;
        }
    }

    // The root of a component is always its lowest index, so iterating in index order visits components by their lowest offer id.
    private static void Union(int[] parent, int a, int b)
    {
        var rootA = Find(parent, a);
        var rootB = Find(parent, b);
        if (rootA != rootB)
        {
            parent[Math.Max(rootA, rootB)] = Math.Min(rootA, rootB);
        }
    }

    private static int Find(int[] parent, int index)
    {
        var root = index;
        while (parent[root] != root)
        {
            root = parent[root];
        }

        while (parent[index] != root)
        {
            (parent[index], index) = (root, parent[index]);
        }

        return root;
    }

    private sealed record OfferRow(
        long Id,
        string Url,
        string? Company,
        string Title,
        IList<string> Locations,
        Guid? GroupId,
        DateTimeOffset FetchedAt,
        string Text,
        string TextHash,
        bool TooLarge);

    private sealed record StoredEmbedding(long OfferId, string Model, string TextHash, IList<float> Vector);

    private sealed record Snapshot(List<OfferRow> Offers, Dictionary<long, StoredEmbedding> Embeddings);

    private sealed record Embedded(int Count, decimal CostUsd);

    private sealed record RunPlan(Dictionary<Guid, List<long>> Writes, DeduplicationRunSummary Summary);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deduplication run: {OffersAssigned} offers assigned, {GroupsCreated} groups created, {GroupsMerged} merged, {GroupsSplit} split, {OffersEmbedded} offers embedded, {OffersTooLargeToEmbed} too large to embed; total cost {TotalCostUsd} USD")]
    private static partial void LogRunSummary(ILogger logger, int offersAssigned, int groupsCreated, int groupsMerged, int groupsSplit, int offersEmbedded, int offersTooLargeToEmbed, decimal totalCostUsd);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
