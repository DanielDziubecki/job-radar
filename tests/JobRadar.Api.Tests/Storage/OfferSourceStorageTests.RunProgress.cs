using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Storage;

/// <summary>#368: the run progress of a managed source (stage, counters and UTC times), written against the current archive key.</summary>
public sealed partial class OfferSourceStorageTests
{
    private static readonly DateTimeOffset StartedAt = new(2027, 1, 8, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ProgressAt = new(2027, 1, 8, 9, 5, 30, TimeSpan.Zero);

    private static async Task<(long Id, string Key)> AddStartedSourceAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var store = new OfferSourceStore(context);
        var added = await store.AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
        Assert.True(await store.StartRunAsync(added.ArchiveKey, StartedAt, CancellationToken.None));
        return (added.Id, added.ArchiveKey);
    }

    private static async Task<OfferSource> ReadAsync(string connectionString, long id)
    {
        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var source = await new OfferSourceStore(fresh).FindAsync(id, CancellationToken.None);
        Assert.NotNull(source);
        return source;
    }

    private static (string? Stage, int? Pages, int? Total, int? Offers, int? Saved, DateTimeOffset? Started, DateTimeOffset? Updated, DateTimeOffset? Requested, string Key) Progress(OfferSource s) =>
        (s.RunStage, s.PagesScanned, s.PagesTotal, s.OffersScanned, s.OffersSaved, s.RunStartedAt, s.ProgressUpdatedAt, s.RunRequestedAt, s.ArchiveKey);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StartingARunSetsTheIngestionStageZeroCountersAndBothTimesInUtc()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, _) = await AddStartedSourceAsync(connectionString);

        var found = await ReadAsync(connectionString, id);
        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var listed = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
        foreach (var row in new[] { found, listed })
        {
            Assert.Equal("ingestion", row.RunStage);
            Assert.Equal(0, row.PagesScanned);
            Assert.Equal(0, row.OffersScanned);
            Assert.Equal(0, row.OffersSaved);
            Assert.Null(row.PagesTotal);
            Assert.Equal(StartedAt, row.RunStartedAt);
            Assert.Equal(StartedAt, row.ProgressUpdatedAt);
            Assert.Equal(TimeSpan.Zero, row.RunStartedAt!.Value.Offset);
            Assert.Equal(TimeSpan.Zero, row.ProgressUpdatedAt!.Value.Offset);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReportingProgressStoresTheStageCountersAndProgressTimeAndKeepsTheStartTime()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key) = await AddStartedSourceAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).ReportProgressAsync(key, "ingestion", 3, 10, 42, ProgressAt, CancellationToken.None));
        }

        var row = await ReadAsync(connectionString, id);
        Assert.Equal("ingestion", row.RunStage);
        Assert.Equal(3, row.PagesScanned);
        Assert.Equal(10, row.PagesTotal);
        Assert.Equal(42, row.OffersScanned);
        Assert.Equal(ProgressAt, row.ProgressUpdatedAt);
        Assert.Equal(StartedAt, row.RunStartedAt);
        Assert.Equal(TimeSpan.Zero, row.ProgressUpdatedAt!.Value.Offset);
        Assert.Equal(TimeSpan.Zero, row.RunStartedAt!.Value.Offset);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("processing", "processing")]
    [Trait("Category", "Integration")]
    public async Task RecordingAFetchResultSetsOffersSavedAndTheNextStageAndKeepsTheScanCounters(string? nextStage, string? expectedStage)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key) = await AddStartedSourceAsync(connectionString);
        var runAt = new DateTimeOffset(2027, 1, 8, 9, 10, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            Assert.True(await store.ReportProgressAsync(key, "ingestion", 3, 10, 42, ProgressAt, CancellationToken.None));
            await store.RecordFetchResultAsync(
                key, new OfferSourceFetchResult(runAt, OfferSourceFetchStatus.Succeeded, 40, null) { OffersSaved = 5 }, nextStage, CancellationToken.None);
        }

        var row = await ReadAsync(connectionString, id);
        Assert.Equal(expectedStage, row.RunStage);
        Assert.Equal(5, row.OffersSaved);
        Assert.Equal(runAt, row.LastRunAt);
        Assert.Equal(OfferSourceFetchStatus.Succeeded, row.LastStatus);
        Assert.Equal(40, row.OffersRead);
        Assert.Null(row.FailureReason);
        Assert.Equal(3, row.PagesScanned);
        Assert.Equal(10, row.PagesTotal);
        Assert.Equal(42, row.OffersScanned);
        Assert.Equal(StartedAt, row.RunStartedAt);
        Assert.Equal(ProgressAt, row.ProgressUpdatedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecordingAFetchResultWithTheThreeArgumentOverloadClearsTheStage()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key) = await AddStartedSourceAsync(connectionString);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new OfferSourceStore(context).RecordFetchResultAsync(
                key, new OfferSourceFetchResult(StartedAt, OfferSourceFetchStatus.Succeeded, 2, null), CancellationToken.None);
        }

        var row = await ReadAsync(connectionString, id);
        Assert.Null(row.RunStage);
        Assert.Null(row.OffersSaved);
        Assert.Equal(0, row.PagesScanned);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecordingAFetchResultWithANextStageOnASourceWithoutARunLeavesNoStage()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        var runAt = new DateTimeOffset(2027, 1, 8, 9, 10, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            var added = await store.AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
            id = added.Id;
            await store.RecordFetchResultAsync(
                added.ArchiveKey, new OfferSourceFetchResult(runAt, OfferSourceFetchStatus.Failed, 0, "http_error") { OffersSaved = 5 }, OfferSource.RunStageProcessing, CancellationToken.None);
        }

        var row = await ReadAsync(connectionString, id);
        Assert.Null(row.RunStage);
        Assert.Equal(5, row.OffersSaved);
        Assert.Equal(runAt, row.LastRunAt);
        Assert.Equal(OfferSourceFetchStatus.Failed, row.LastStatus);
        Assert.Equal("http_error", row.FailureReason);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecordingAFetchResultWithANextStageAfterAResetLeavesNoStage()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key) = await AddStartedSourceAsync(connectionString);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            Assert.True(await store.ResetRunAsync(id, CancellationToken.None));
            await store.RecordFetchResultAsync(
                key, new OfferSourceFetchResult(StartedAt, OfferSourceFetchStatus.Succeeded, 4, null) { OffersSaved = 2 }, OfferSource.RunStageProcessing, CancellationToken.None);
        }

        var row = await ReadAsync(connectionString, id);
        Assert.Null(row.RunStage);
        Assert.Equal(2, row.OffersSaved);
        Assert.Equal(4, row.OffersRead);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EndingARunClearsTheStageAndKeepsEveryCounterAndTime()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key) = await AddStartedSourceAsync(connectionString);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            Assert.True(await store.ReportProgressAsync(key, "ingestion", 3, 10, 42, ProgressAt, CancellationToken.None));
            await store.RecordFetchResultAsync(
                key, new OfferSourceFetchResult(StartedAt, OfferSourceFetchStatus.Succeeded, 40, null) { OffersSaved = 5 }, OfferSource.RunStageProcessing, CancellationToken.None);
            Assert.True(await store.EndRunAsync(key, CancellationToken.None));
        }

        var row = await ReadAsync(connectionString, id);
        Assert.Null(row.RunStage);
        Assert.Equal(3, row.PagesScanned);
        Assert.Equal(10, row.PagesTotal);
        Assert.Equal(42, row.OffersScanned);
        Assert.Equal(5, row.OffersSaved);
        Assert.Equal(StartedAt, row.RunStartedAt);
        Assert.Equal(ProgressAt, row.ProgressUpdatedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AReplacementClearsTheRunProgressAndWritesWithTheOldKeyChangeNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, oldKey) = await AddStartedSourceAsync(connectionString);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            Assert.True(await store.ReportProgressAsync(oldKey, "ingestion", 3, 10, 42, ProgressAt, CancellationToken.None));
            await store.RecordFetchResultAsync(oldKey, new OfferSourceFetchResult(StartedAt, OfferSourceFetchStatus.Failed, 1, "http_error") { OffersSaved = 1 }, CancellationToken.None);
            Assert.True(await store.StartRunAsync(oldKey, StartedAt, CancellationToken.None));
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.RssKind, "https://example.test/other-feed", null, enabled: true, CancellationToken.None));
        }

        var replaced = await ReadAsync(connectionString, id);
        Assert.NotEqual(oldKey, replaced.ArchiveKey);
        Assert.Null(replaced.RunStage);
        Assert.Null(replaced.RunStartedAt);
        Assert.Null(replaced.ProgressUpdatedAt);
        Assert.Null(replaced.PagesScanned);
        Assert.Null(replaced.PagesTotal);
        Assert.Null(replaced.OffersScanned);
        Assert.Null(replaced.OffersSaved);
        Assert.Null(replaced.LastRunAt);
        Assert.Null(replaced.LastStatus);
        Assert.Null(replaced.OffersRead);
        Assert.Null(replaced.FailureReason);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            Assert.False(await store.StartRunAsync(oldKey, ProgressAt, CancellationToken.None));
            Assert.False(await store.ReportProgressAsync(oldKey, "ingestion", 9, 10, 99, ProgressAt, CancellationToken.None));
            await store.RecordFetchResultAsync(
                oldKey, new OfferSourceFetchResult(ProgressAt, OfferSourceFetchStatus.Succeeded, 7, null) { OffersSaved = 7 }, OfferSource.RunStageProcessing, CancellationToken.None);
            Assert.False(await store.EndRunAsync(oldKey, CancellationToken.None));
        }

        var after = await ReadAsync(connectionString, id);
        Assert.Equal(Progress(replaced), Progress(after));
        Assert.Equal((replaced.LastRunAt, replaced.LastStatus, replaced.OffersRead, replaced.FailureReason), (after.LastRunAt, after.LastStatus, after.OffersRead, after.FailureReason));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ResettingARunClearsTheStageAndTheRequestAndALaterProgressWriteChangesNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key) = await AddStartedSourceAsync(connectionString);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            Assert.True(await store.ReportProgressAsync(key, "ingestion", 3, 10, 42, ProgressAt, CancellationToken.None));
            Assert.True(await store.RequestRunAsync(id, CancellationToken.None));
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            Assert.True(await store.ResetRunAsync(id, CancellationToken.None));
            Assert.False(await store.ReportProgressAsync(key, "ingestion", 9, 10, 99, new DateTimeOffset(2027, 1, 8, 9, 20, 0, TimeSpan.Zero), CancellationToken.None));
            Assert.False(await store.ResetRunAsync(id + 1000, CancellationToken.None));
            Assert.Empty(await store.ListRunRequestsAsync(CancellationToken.None));
        }

        var row = await ReadAsync(connectionString, id);
        Assert.Null(row.RunStage);
        Assert.Null(row.RunRequestedAt);
        Assert.Equal(3, row.PagesScanned);
        Assert.Equal(42, row.OffersScanned);
        Assert.Equal(ProgressAt, row.ProgressUpdatedAt);
    }

    public static TheoryData<string, Type> InvalidRunWrites => new()
    {
        { "start-non-utc", typeof(ArgumentException) },
        { "report-non-utc", typeof(ArgumentException) },
        { "report-negative-pages", typeof(ArgumentOutOfRangeException) },
        { "report-negative-total", typeof(ArgumentOutOfRangeException) },
        { "report-negative-offers", typeof(ArgumentOutOfRangeException) },
        { "report-blank-stage", typeof(ArgumentException) },
        { "report-long-stage", typeof(ArgumentException) },
        { "record-blank-stage", typeof(ArgumentException) },
        { "record-long-stage", typeof(ArgumentException) },
        { "record-negative-saved", typeof(ArgumentOutOfRangeException) },
    };

    [Theory]
    [MemberData(nameof(InvalidRunWrites))]
    [Trait("Category", "Integration")]
    public async Task AnInvalidRunWriteThrowsAndChangesNothing(string write, Type expected)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key) = await AddStartedSourceAsync(connectionString);
        var before = await ReadAsync(connectionString, id);
        var warsaw = new DateTimeOffset(2027, 1, 8, 10, 0, 0, TimeSpan.FromHours(1));
        var longStage = new string('x', OfferSource.MaxRunStageLength + 1);
        var result = new OfferSourceFetchResult(StartedAt, OfferSourceFetchStatus.Succeeded, 1, null);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            Func<Task> act = write switch
            {
                "start-non-utc" => () => store.StartRunAsync(key, warsaw, CancellationToken.None),
                "report-non-utc" => () => store.ReportProgressAsync(key, "ingestion", 1, 2, 3, warsaw, CancellationToken.None),
                "report-negative-pages" => () => store.ReportProgressAsync(key, "ingestion", -1, 2, 3, ProgressAt, CancellationToken.None),
                "report-negative-total" => () => store.ReportProgressAsync(key, "ingestion", 1, -2, 3, ProgressAt, CancellationToken.None),
                "report-negative-offers" => () => store.ReportProgressAsync(key, "ingestion", 1, 2, -3, ProgressAt, CancellationToken.None),
                "report-blank-stage" => () => store.ReportProgressAsync(key, " ", 1, 2, 3, ProgressAt, CancellationToken.None),
                "report-long-stage" => () => store.ReportProgressAsync(key, longStage, 1, 2, 3, ProgressAt, CancellationToken.None),
                "record-blank-stage" => () => store.RecordFetchResultAsync(key, result, " ", CancellationToken.None),
                "record-long-stage" => () => store.RecordFetchResultAsync(key, result, longStage, CancellationToken.None),
                "record-negative-saved" => () => store.RecordFetchResultAsync(key, result with { OffersSaved = -1 }, CancellationToken.None),
                _ => throw new ArgumentOutOfRangeException(nameof(write)),
            };
            var thrown = await Assert.ThrowsAnyAsync<ArgumentException>(act);
            Assert.IsType(expected, thrown);
        }

        var after = await ReadAsync(connectionString, id);
        Assert.Equal(Progress(before), Progress(after));
        Assert.Equal((before.LastRunAt, before.LastStatus, before.OffersRead), (after.LastRunAt, after.LastStatus, after.OffersRead));
    }
}
