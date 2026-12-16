using System.Data;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Core.Deduplication;

/// <summary>
/// Deduplication pass 1: groups offers by exact keys. Runs must not overlap with each other or with extraction;
/// the caller that schedules it (the daily pipeline) runs them one at a time.
/// </summary>
public interface IDeduplicationJob
{
    /// <summary>Assigns a <see cref="Offer.DedupGroupId"/> to every offer from its current keys; returns the run's counts.</summary>
    Task<DeduplicationRunSummary> RunAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The outcome of one run. <see cref="OffersAssigned"/> counts offers whose group id changed (from null too);
/// <see cref="GroupsCreated"/> counts fresh group ids; <see cref="GroupsMerged"/> counts ids held at the start
/// that no offer holds after the run; <see cref="GroupsSplit"/> counts ids whose holders at the start now span
/// more than one group.
/// </summary>
public sealed record DeduplicationRunSummary(int OffersAssigned, int GroupsCreated, int GroupsMerged, int GroupsSplit);

/// <summary>
/// Loads the keys and the stored group id of every offer and links two offers when they share the normalized
/// URL or the company/title/locations key (<see cref="ExactDedupKeys"/>); links are transitive. Each connected
/// component becomes one group. A group id held at the start is kept by the component that holds its anchor, the
/// lowest offer id carrying it at the start; a component holding several anchors keeps the id with the lowest
/// anchor (a merge), and a component holding none gets a fresh id. Only changed rows are written, in one
/// transaction. Logs and spans carry counts only, never offer text.
/// </summary>
public sealed partial class DeduplicationJob(IServiceScopeFactory scopes, ILogger<DeduplicationJob> logger) : IDeduplicationJob
{
    /// <summary>The name of the run's span.</summary>
    public const string SpanName = "deduplication.run";

    /// <inheritdoc />
    public async Task<DeduplicationRunSummary> RunAsync(CancellationToken cancellationToken)
    {
        using var activity = JobRadarActivitySources.ActivitySource.StartActivity(SpanName);
        DeduplicationRunSummary summary;
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
            var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var offers = await context.Offers.AsNoTracking()
                    .OrderBy(o => o.Id)
                    .Select(o => new OfferKeys(o.Id, o.Url, o.Company, o.Title, o.Locations, o.DedupGroupId))
                    .ToListAsync(cancellationToken).ConfigureAwait(false);

                var plan = Plan(offers);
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

        activity?.SetTag("jobradar.deduplication.offers_assigned", summary.OffersAssigned);
        activity?.SetTag("jobradar.deduplication.groups_created", summary.GroupsCreated);
        activity?.SetTag("jobradar.deduplication.groups_merged", summary.GroupsMerged);
        activity?.SetTag("jobradar.deduplication.groups_split", summary.GroupsSplit);
        LogRunSummary(logger, summary.OffersAssigned, summary.GroupsCreated, summary.GroupsMerged, summary.GroupsSplit);
        return summary;
    }

    /// <summary>Computes the group of every offer (given in ascending id order) and the writes and counts of the run.</summary>
    private static RunPlan Plan(List<OfferKeys> offers)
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

    private sealed record OfferKeys(long Id, string Url, string? Company, string Title, IList<string> Locations, Guid? GroupId);

    private sealed record RunPlan(Dictionary<Guid, List<long>> Writes, DeduplicationRunSummary Summary);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deduplication run: {OffersAssigned} offers assigned, {GroupsCreated} groups created, {GroupsMerged} merged, {GroupsSplit} split")]
    private static partial void LogRunSummary(ILogger logger, int offersAssigned, int groupsCreated, int groupsMerged, int groupsSplit);
}
