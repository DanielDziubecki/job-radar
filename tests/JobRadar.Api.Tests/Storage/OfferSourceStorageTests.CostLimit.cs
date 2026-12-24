using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Storage;

/// <summary>#430: the run_cost_limit marker of a source whose offers a run left unread at its spending limit.</summary>
public sealed partial class OfferSourceStorageTests
{
    private static readonly DateTimeOffset FetchedAt = new(2027, 1, 9, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkingTheCostLimitSetsOnlyTheReasonOfTheRowWithThatCurrentKey()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        long otherId;
        string archiveKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            var added = await store.AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
            var other = await store.AddAsync("Other", OfferSource.RssKind, "https://example.test/other", null, enabled: true, CancellationToken.None);
            (id, otherId, archiveKey) = (added.Id, other.Id, added.ArchiveKey);
            await store.RecordFetchResultAsync(archiveKey, new OfferSourceFetchResult(FetchedAt, OfferSourceFetchStatus.Succeeded, 12, null) { OffersSaved = 7 }, CancellationToken.None);
            await store.RecordFetchResultAsync(other.ArchiveKey, new OfferSourceFetchResult(FetchedAt, OfferSourceFetchStatus.Succeeded, 3, null) { OffersSaved = 3 }, CancellationToken.None);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).MarkRunCostLimitAsync(archiveKey, CancellationToken.None));
            Assert.False(await new OfferSourceStore(context).MarkRunCostLimitAsync("src-000000000000", CancellationToken.None));
        }

        var row = await ReadAsync(connectionString, id);
        Assert.Equal(
            (OfferSource.RunCostLimitReason, (OfferSourceFetchStatus?)OfferSourceFetchStatus.Succeeded, (int?)12, (int?)7, (DateTimeOffset?)FetchedAt),
            (row.FailureReason, row.LastStatus, row.OffersRead, row.OffersSaved, row.LastRunAt));
        Assert.Null((await ReadAsync(connectionString, otherId)).FailureReason);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheNextSuccessfulFetchResultClearsTheCostLimitMarker()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        string archiveKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            var added = await store.AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
            (id, archiveKey) = (added.Id, added.ArchiveKey);
            await store.RecordFetchResultAsync(archiveKey, new OfferSourceFetchResult(FetchedAt, OfferSourceFetchStatus.Succeeded, 12, null), CancellationToken.None);
            await store.MarkRunCostLimitAsync(archiveKey, CancellationToken.None);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new OfferSourceStore(context).RecordFetchResultAsync(
                archiveKey, new OfferSourceFetchResult(FetchedAt.AddDays(1), OfferSourceFetchStatus.Succeeded, 5, null), CancellationToken.None);
        }

        Assert.Null((await ReadAsync(connectionString, id)).FailureReason);
    }
}
