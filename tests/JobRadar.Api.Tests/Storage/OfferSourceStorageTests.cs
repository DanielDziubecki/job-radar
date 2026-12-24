using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Api.Tests.Storage;

/// <summary>#163: the managed offer source store over Postgres (AC1–AC7); #239: criteria and run requests.</summary>
public sealed partial class OfferSourceStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddingASourceStoresItsSettingsAndAGeneratedArchiveKeyWithNoFetchResult()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            var added = await store.AddAsync("My RSS board", OfferSource.RssKind, "https://example.test/feed", "remote ok", enabled: true, CancellationToken.None);
            Assert.Matches("^src-[0-9a-f]{12}$", added.ArchiveKey);
            Assert.NotEqual("My RSS board", added.ArchiveKey);
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var rows = await new OfferSourceStore(fresh).ListAsync(CancellationToken.None);
            var row = Assert.Single(rows);
            Assert.Matches("^src-[0-9a-f]{12}$", row.ArchiveKey);
            Assert.NotEqual("My RSS board", row.ArchiveKey);
            Assert.Equal("My RSS board", row.DisplayName);
            Assert.Equal(OfferSource.RssKind, row.Kind);
            Assert.Equal("https://example.test/feed", row.Url);
            Assert.Equal("remote ok", row.Filter);
            Assert.True(row.Enabled);
            Assert.Null(row.LastRunAt);
            Assert.Null(row.LastStatus);
            Assert.Null(row.OffersRead);
            Assert.Null(row.FailureReason);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecordingAResultForTheCurrentArchiveKeyStoresExactlyItsValues()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        string archiveKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var added = await new OfferSourceStore(context).AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
            archiveKey = added.ArchiveKey;
        }

        var runAt = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new OfferSourceStore(context).RecordFetchResultAsync(
                archiveKey, new OfferSourceFetchResult(runAt, OfferSourceFetchStatus.Failed, 0, "http_error"), CancellationToken.None);
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal(runAt, row.LastRunAt);
            Assert.Equal(OfferSourceFetchStatus.Failed, row.LastStatus);
            Assert.Equal(0, row.OffersRead);
            Assert.Equal("http_error", row.FailureReason);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecordingASucceededResultStoresNoFailureReason()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        string archiveKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var added = await new OfferSourceStore(context).AddAsync("Board", OfferSource.JustJoinItKind, "https://example.test/api", null, enabled: true, CancellationToken.None);
            archiveKey = added.ArchiveKey;
        }

        var runAt = new DateTimeOffset(2026, 12, 26, 6, 30, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new OfferSourceStore(context).RecordFetchResultAsync(
                archiveKey, new OfferSourceFetchResult(runAt, OfferSourceFetchStatus.Succeeded, 7, null), CancellationToken.None);
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal(runAt, row.LastRunAt);
            Assert.Equal(OfferSourceFetchStatus.Succeeded, row.LastStatus);
            Assert.Equal(7, row.OffersRead);
            Assert.Null(row.FailureReason);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecordingAResultForAnUnknownArchiveKeyChangesNothingAndDoesNotThrow()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new OfferSourceStore(context).AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new OfferSourceStore(context).RecordFetchResultAsync(
                "src-000000000000", new OfferSourceFetchResult(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero), OfferSourceFetchStatus.Succeeded, 3, null), CancellationToken.None);
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Null(row.LastRunAt);
            Assert.Null(row.LastStatus);
            Assert.Null(row.OffersRead);
            Assert.Null(row.FailureReason);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenamingASourceKeepsItsArchiveKeyAndEveryFetchStatusValue()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        string archiveKey;
        var runAt = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            var added = await store.AddAsync("Old name", OfferSource.RssKind, "https://example.test/feed", "remote ok", enabled: true, CancellationToken.None);
            id = added.Id;
            archiveKey = added.ArchiveKey;
            await store.RecordFetchResultAsync(archiveKey, new OfferSourceFetchResult(runAt, OfferSourceFetchStatus.Failed, 0, "http_error"), CancellationToken.None);
            await SeedRunProgressAsync(store, archiveKey);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "New name", OfferSource.RssKind, "https://example.test/feed", "remote ok", enabled: true, CancellationToken.None));
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal("New name", row.DisplayName);
            Assert.Equal(archiveKey, row.ArchiveKey);
            Assert.Equal(runAt, row.LastRunAt);
            Assert.Equal(OfferSourceFetchStatus.Failed, row.LastStatus);
            Assert.Equal(0, row.OffersRead);
            Assert.Equal("http_error", row.FailureReason);
            AssertSeededRunProgress(row);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task TogglingASourceKeepsItsArchiveKeyAndEveryFetchStatusValue(bool enabledAfterEdit)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        string archiveKey;
        var runAt = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            var added = await store.AddAsync("Board", OfferSource.NoFluffJobsKind, "https://example.test/jobs", null, enabled: !enabledAfterEdit, CancellationToken.None);
            id = added.Id;
            archiveKey = added.ArchiveKey;
            await store.RecordFetchResultAsync(archiveKey, new OfferSourceFetchResult(runAt, OfferSourceFetchStatus.Failed, 5, "http_error"), CancellationToken.None);
            await SeedRunProgressAsync(store, archiveKey);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.NoFluffJobsKind, "https://example.test/jobs", null, enabledAfterEdit, CancellationToken.None));
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal(enabledAfterEdit, row.Enabled);
            Assert.Equal(archiveKey, row.ArchiveKey);
            Assert.Equal(runAt, row.LastRunAt);
            Assert.Equal(OfferSourceFetchStatus.Failed, row.LastStatus);
            Assert.Equal(5, row.OffersRead);
            Assert.Equal("http_error", row.FailureReason);
            AssertSeededRunProgress(row);
        }
    }

    /// <summary>A run in stage processing with known counters and times, as <see cref="AssertSeededRunProgress"/> expects.</summary>
    private static async Task SeedRunProgressAsync(OfferSourceStore store, string archiveKey)
    {
        Assert.True(await store.StartRunAsync(archiveKey, new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero), CancellationToken.None));
        Assert.True(await store.ReportProgressAsync(archiveKey, OfferSource.RunStageProcessing, 3, 10, 42, new DateTimeOffset(2026, 12, 26, 8, 5, 0, TimeSpan.Zero), CancellationToken.None));
    }

    private static void AssertSeededRunProgress(OfferSource row)
    {
        Assert.Equal(OfferSource.RunStageProcessing, row.RunStage);
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero), row.RunStartedAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 8, 5, 0, TimeSpan.Zero), row.ProgressUpdatedAt);
        Assert.Equal(3, row.PagesScanned);
        Assert.Equal(10, row.PagesTotal);
        Assert.Equal(42, row.OffersScanned);
        Assert.Equal(0, row.OffersSaved);
    }

    public static TheoryData<string, string, string?> ReplacementCases => new()
    {
        { OfferSource.JustJoinItKind, "https://example.test/feed", "remote ok" },
        { OfferSource.RssKind, "https://example.test/other-feed", "remote ok" },
        { OfferSource.RssKind, "https://example.test/feed", "onsite only" },
    };

    [Theory]
    [MemberData(nameof(ReplacementCases))]
    [Trait("Category", "Integration")]
    public async Task ReplacingTheKindUrlOrFilterGetsAFreshKeyResetsStatusAndKeepsEveryColumnOfTheOldArchive(string kind, string url, string? filter)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        string oldKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            var added = await store.AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", "remote ok", enabled: true, CancellationToken.None);
            id = added.Id;
            oldKey = added.ArchiveKey;
            await SeedArchiveAsync(context, oldKey);
            await store.RecordFetchResultAsync(oldKey, new OfferSourceFetchResult(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero), OfferSourceFetchStatus.Failed, 1, "http_error"), CancellationToken.None);
        }

        var before = await ArchiveSnapshotAsync(connectionString, oldKey);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            var original = Assert.Single(await store.ListAsync(CancellationToken.None));
            Assert.Equal("http_error", original.FailureReason);
            Assert.True(await store.EditAsync(id, "Board", kind, url, filter, enabled: true, CancellationToken.None));
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal(id, row.Id);
            Assert.NotEqual(oldKey, row.ArchiveKey);
            Assert.Matches("^src-[0-9a-f]{12}$", row.ArchiveKey);
            Assert.Equal(kind, row.Kind);
            Assert.Equal(url, row.Url);
            Assert.Equal(filter, row.Filter);
            Assert.Null(row.LastRunAt);
            Assert.Null(row.LastStatus);
            Assert.Null(row.OffersRead);
            Assert.Null(row.FailureReason);
        }

        Assert.Equal(before, await ArchiveSnapshotAsync(connectionString, oldKey));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AStaleResultRecordedAfterAReplacementLeavesTheReplacementsStatusNull()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        string oldKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var added = await new OfferSourceStore(context).AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
            id = added.Id;
            oldKey = added.ArchiveKey;
        }

        string newKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.RssKind, "https://example.test/other-feed", null, enabled: true, CancellationToken.None);
            newKey = Assert.Single(await new OfferSourceStore(context).ListAsync(CancellationToken.None)).ArchiveKey;
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new OfferSourceStore(context).RecordFetchResultAsync(
                oldKey, new OfferSourceFetchResult(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero), OfferSourceFetchStatus.Succeeded, 4, null), CancellationToken.None);
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal(newKey, row.ArchiveKey);
            Assert.NotEqual(oldKey, row.ArchiveKey);
            Assert.Null(row.LastRunAt);
            Assert.Null(row.LastStatus);
            Assert.Null(row.OffersRead);
            Assert.Null(row.FailureReason);
        }
    }

    /// <summary>Seeds one raw offer and its linked normalized offer under the archive key, through the context.</summary>
    private static async Task SeedArchiveAsync(OfferDbContext context, string archiveKey)
    {
        var raw = new RawOffer(archiveKey, "x-1", new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero), "Made-up offer https://example.test/1", new string('a', 64));
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        context.Offers.Add(new Offer("Engineer", "https://example.test/1", raw.Id) { Company = "Fictional Co", RequiredSkills = { "C#" } });
        await context.SaveChangesAsync();
    }

    /// <summary>Every column of the raw offer and its linked normalized offer under the key, read through a fresh context.</summary>
    private static async Task<(string Raw, string Offer)> ArchiveSnapshotAsync(string connectionString, string archiveKey)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = await context.RawOffers.AsNoTracking().SingleAsync(r => r.Source == archiveKey);
        var offer = await context.Offers.AsNoTracking().SingleAsync(o => o.RawOfferId == raw.Id);
        var rawText = FormattableString.Invariant($"{raw.Id}|{raw.Source}|{raw.ExternalId}|{raw.FetchedAt.UtcTicks}|{raw.Payload}|{raw.ContentHash}");
        var offerText = FormattableString.Invariant($"{offer.Id}|{offer.RawOfferId}|{offer.Title}|{offer.Url}|{offer.Company}|{offer.Seniority}|{string.Join(",", offer.ContractTypes)}|{offer.WorkMode}|{string.Join(",", offer.Locations)}|{string.Join(",", offer.RequiredSkills)}|{string.Join(",", offer.NiceToHaveSkills)}|{offer.PostedDate}|{offer.DedupGroupId}|{offer.SearchVector}");
        return (rawText, offerText);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemovingAndReAddingASourceGetsAFreshKeyAndKeepsEveryColumnOfTheOldArchive()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        string oldKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            var added = await store.AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", "remote ok", enabled: true, CancellationToken.None);
            id = added.Id;
            oldKey = added.ArchiveKey;
            await SeedArchiveAsync(context, oldKey);
            await store.RecordFetchResultAsync(oldKey, new OfferSourceFetchResult(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero), OfferSourceFetchStatus.Succeeded, 1, null), CancellationToken.None);
        }

        var before = await ArchiveSnapshotAsync(connectionString, oldKey);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).RemoveAsync(id, CancellationToken.None));
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(fresh);
            Assert.Null(await store.FindAsync(id, CancellationToken.None));
            Assert.Empty(await store.ListAsync(CancellationToken.None));
        }

        string newKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var readded = await new OfferSourceStore(context).AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", "remote ok", enabled: true, CancellationToken.None);
            newKey = readded.ArchiveKey;
        }

        Assert.NotEqual(oldKey, newKey);
        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal(newKey, row.ArchiveKey);
            Assert.Null(row.LastRunAt);
            Assert.Null(row.LastStatus);
            Assert.Null(row.OffersRead);
            Assert.Null(row.FailureReason);
        }

        Assert.Equal(before, await ArchiveSnapshotAsync(connectionString, oldKey));
    }

    public static TheoryData<string, string, string, string> InvalidSettings => new()
    {
        { "", OfferSource.RssKind, "https://example.test/feed", "displayName" },
        { "   ", OfferSource.RssKind, "https://example.test/feed", "displayName" },
        { new string('n', 101), OfferSource.RssKind, "https://example.test/feed", "displayName" },
        { "Board", "Recording", "https://example.test/feed", "kind" },
        { "Board", "", "https://example.test/feed", "kind" },
        { "Board", OfferSource.RssKind, "", "url" },
        { "Board", OfferSource.RssKind, "feed.xml", "url" },
        { "Board", OfferSource.RssKind, "ftp://example.test/feed", "url" },
    };

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    [Trait("Category", "Integration")]
    public async Task AddingWithInvalidSettingsThrowsNamingTheSettingAndInsertsNothing(string displayName, string kind, string url, string expectedParam)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                new OfferSourceStore(context).AddAsync(displayName, kind, url, null, enabled: true, CancellationToken.None));
            Assert.Equal(expectedParam, error.ParamName);
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Empty(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
        }
    }

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    [Trait("Category", "Integration")]
    public async Task EditingWithInvalidSettingsThrowsNamingTheSettingAndChangesNothing(string displayName, string kind, string url, string expectedParam)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        string archiveKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var added = await new OfferSourceStore(context).AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", "remote ok", enabled: true, CancellationToken.None);
            id = added.Id;
            archiveKey = added.ArchiveKey;
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                new OfferSourceStore(context).EditAsync(id, displayName, kind, url, null, enabled: false, CancellationToken.None));
            Assert.Equal(expectedParam, error.ParamName);
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal("Board", row.DisplayName);
            Assert.Equal(archiveKey, row.ArchiveKey);
            Assert.Equal(OfferSource.RssKind, row.Kind);
            Assert.Equal("https://example.test/feed", row.Url);
            Assert.Equal("remote ok", row.Filter);
            Assert.True(row.Enabled);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddingRetriesPastKeysAlreadyUsedByTheArchiveAndByManagedSources()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var archivedKey = OfferSource.ArchiveKeyPrefix + new string('a', 12);
        var existingManagedKey = OfferSource.ArchiveKeyPrefix + new string('b', 12);
        var freeKey = OfferSource.ArchiveKeyPrefix + new string('f', 12);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var rawStore = new RawOfferStore(context);
            var fetchedAt = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
            foreach (var source in new[] { "fixture", "rehearsal", archivedKey })
            {
                await rawStore.AddAsync(new RawOffer(source, "x-1", fetchedAt, "Made-up offer https://example.test/1", new string('a', 64)), CancellationToken.None);
            }

            await new OfferSourceStore(context, () => existingManagedKey).AddAsync("Existing", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
        }

        var candidates = new Queue<string>([archivedKey, existingManagedKey, freeKey]);
        string storedKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context, candidates.Dequeue);
            storedKey = (await store.AddAsync("New board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None)).ArchiveKey;
        }

        Assert.Equal(freeKey, storedKey);
        Assert.Empty(candidates);
        string[] configuredNames = ["fixture"];
        Assert.DoesNotContain(storedKey, new[] { "fixture", "rehearsal", archivedKey, existingManagedKey }.Concat(configuredNames));
        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var keys = (await new OfferSourceStore(fresh).ListAsync(CancellationToken.None)).Select(s => s.ArchiveKey).ToList();
            Assert.Equal(2, keys.Count);
            Assert.Contains(freeKey, keys);
            Assert.Equal(2, keys.Distinct(StringComparer.Ordinal).Count());
        }
    }

    // ---- #239: criteria and run requests ---------------------------------------------------------------------

    private const string CriteriaA = """{"criteria": [{"id": "c1", "text": "Remote work"}, {"id": "c2", "text": "B2B contract"}]}""";
    private const string CriteriaAReformatted = """{ "criteria" : [ { "text" : "Remote work", "id" : "c1" }, { "text" : "B2B contract", "id" : "c2" } ] }""";
    private const string CriteriaB = """{"criteria": [{"id": "c1", "text": "Hybrid in Warsaw"}]}""";

    private static bool SameJson(string expected, string? actual)
    {
        Assert.NotNull(actual);
        using var a = JsonDocument.Parse(expected);
        using var b = JsonDocument.Parse(actual);
        return JsonElement.DeepEquals(a.RootElement, b.RootElement);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASourceAddedWithCriteriaReadsThemBackFromAFreshContext()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            id = (await new OfferSourceStore(context).AddAsync("Board", OfferSource.JustJoinItKind, "https://example.test/api", null, CriteriaA, enabled: true, CancellationToken.None)).Id;
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(fresh);
            Assert.True(SameJson(CriteriaA, Assert.Single(await store.ListAsync(CancellationToken.None)).Criteria));
            Assert.True(SameJson(CriteriaA, (await store.FindAsync(id, CancellationToken.None))!.Criteria));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASourceAddedWithoutCriteriaReadsBackNullCriteria()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new OfferSourceStore(context).AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Null(Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None)).Criteria);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangingOnlyTheCriteriaGetsAFreshKeyResetsStatusAndKeepsTheOldArchive()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        string oldKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            var added = await store.AddAsync("Board", OfferSource.JustJoinItKind, "https://example.test/api", "remote ok", CriteriaA, enabled: true, CancellationToken.None);
            id = added.Id;
            oldKey = added.ArchiveKey;
            await SeedArchiveAsync(context, oldKey);
            await store.RecordFetchResultAsync(oldKey, new OfferSourceFetchResult(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero), OfferSourceFetchStatus.Succeeded, 4, null), CancellationToken.None);
        }

        var before = await ArchiveSnapshotAsync(connectionString, oldKey);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.JustJoinItKind, "https://example.test/api", "remote ok", CriteriaB, enabled: true, CancellationToken.None));
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal(id, row.Id);
            Assert.NotEqual(oldKey, row.ArchiveKey);
            Assert.Matches("^src-[0-9a-f]{12}$", row.ArchiveKey);
            Assert.Null(row.LastRunAt);
            Assert.Null(row.LastStatus);
            Assert.Null(row.OffersRead);
            Assert.Null(row.FailureReason);
            Assert.True(SameJson(CriteriaB, row.Criteria));
        }

        Assert.Equal(before, await ArchiveSnapshotAsync(connectionString, oldKey));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EditingWithJsonEquivalentCriteriaKeepsTheKeyStatusAndCriteria()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key, runAt) = await AddWithCriteriaAndResultAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.JustJoinItKind, "https://example.test/api", null, CriteriaAReformatted, enabled: true, CancellationToken.None));
        }

        await AssertKeyStatusAndCriteriaAAsync(connectionString, key, runAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenamingThroughTheEditWithoutCriteriaKeepsTheKeyStatusAndCriteria()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key, runAt) = await AddWithCriteriaAndResultAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "Renamed", OfferSource.JustJoinItKind, "https://example.test/api", null, enabled: true, CancellationToken.None));
        }

        await AssertKeyStatusAndCriteriaAAsync(connectionString, key, runAt);
    }

    private static async Task<(long Id, string Key, DateTimeOffset RunAt)> AddWithCriteriaAndResultAsync(string connectionString)
    {
        var runAt = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var store = new OfferSourceStore(context);
        var added = await store.AddAsync("Board", OfferSource.JustJoinItKind, "https://example.test/api", null, CriteriaA, enabled: true, CancellationToken.None);
        await store.RecordFetchResultAsync(added.ArchiveKey, new OfferSourceFetchResult(runAt, OfferSourceFetchStatus.Succeeded, 4, null), CancellationToken.None);
        return (added.Id, added.ArchiveKey, runAt);
    }

    private static async Task AssertKeyStatusAndCriteriaAAsync(string connectionString, string key, DateTimeOffset runAt)
    {
        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
        Assert.Equal(key, row.ArchiveKey);
        Assert.Equal(runAt, row.LastRunAt);
        Assert.Equal(OfferSourceFetchStatus.Succeeded, row.LastStatus);
        Assert.Equal(4, row.OffersRead);
        Assert.True(SameJson(CriteriaA, row.Criteria));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddingWithCriteriaThatIsNotJsonThrowsAndInsertsNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                new OfferSourceStore(context).AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, "remote, B2B", enabled: true, CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Empty(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EditingWithCriteriaThatIsNotJsonThrowsAndChangesNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key, runAt) = await AddWithCriteriaAndResultAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.JustJoinItKind, "https://example.test/api", null, "{not json", enabled: true, CancellationToken.None));
        }

        await AssertKeyStatusAndCriteriaAAsync(connectionString, key, runAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RequestingARunSetsItForThatSourceOnlyAndListsIt()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long first;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            first = (await store.AddAsync("First", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None)).Id;
            await store.AddAsync("Second", OfferSource.RssKind, "https://example.test/other", null, enabled: true, CancellationToken.None);
        }

        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(first, CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var store2 = new OfferSourceStore(fresh);
        var requested = Assert.Single(await store2.ListRunRequestsAsync(CancellationToken.None));
        Assert.Equal(first, requested.Id);
        Assert.NotNull(requested.RunRequestedAt);
        Assert.Equal(TimeSpan.Zero, requested.RunRequestedAt.Value.Offset);
        Assert.InRange(requested.RunRequestedAt.Value, before, DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Null((await store2.ListAsync(CancellationToken.None)).Single(s => s.Id != first).RunRequestedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RequestingARunForAnUnknownIdReturnsFalseAndChangesNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            id = (await new OfferSourceStore(context).AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None)).Id;
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var store = new OfferSourceStore(fresh);
        Assert.False(await store.RequestRunAsync(id + 1000, CancellationToken.None));
        Assert.Empty(await store.ListRunRequestsAsync(CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ClearingARunRequestWithTheCurrentArchiveKeyClearsIt()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        OfferSource added;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            added = await store.AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
            await store.RequestRunAsync(added.Id, CancellationToken.None);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).ClearRunRequestAsync(added.Id, added.ArchiveKey, CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var store2 = new OfferSourceStore(fresh);
        Assert.Null((await store2.FindAsync(added.Id, CancellationToken.None))!.RunRequestedAt);
        Assert.Empty(await store2.ListRunRequestsAsync(CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ClearingARunRequestWithAnOlderRequestTimeKeepsTheNewerRequest()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        OfferSource added;
        DateTimeOffset first;
        DateTimeOffset second;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            added = await store.AddAsync("Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
            await store.RequestRunAsync(added.Id, CancellationToken.None);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            first = (await new OfferSourceStore(context).FindAsync(added.Id, CancellationToken.None))!.RunRequestedAt!.Value;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(5));
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            await store.RequestRunAsync(added.Id, CancellationToken.None);
            second = (await store.FindAsync(added.Id, CancellationToken.None))!.RunRequestedAt!.Value;
        }

        Assert.True(second > first);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            Assert.False(await store.ClearRunRequestAsync(added.Id, added.ArchiveKey, first, CancellationToken.None));
            Assert.False(await store.ClearRunRequestAsync(added.Id, "src-ffffffffffff", second, CancellationToken.None));
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(second, (await new OfferSourceStore(context).FindAsync(added.Id, CancellationToken.None))!.RunRequestedAt);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).ClearRunRequestAsync(added.Id, added.ArchiveKey, second, CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Null((await new OfferSourceStore(fresh).FindAsync(added.Id, CancellationToken.None))!.RunRequestedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task ClearingARunRequestWithAStaleOrUnknownKeyKeepsTheRequest(bool staleKey)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        OfferSource added;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            added = await store.AddAsync("Board", OfferSource.JustJoinItKind, "https://example.test/api", null, CriteriaA, enabled: true, CancellationToken.None);
            await store.RequestRunAsync(added.Id, CancellationToken.None);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(added.Id, "Board", OfferSource.JustJoinItKind, "https://example.test/api", null, CriteriaB, enabled: true, CancellationToken.None));
        }

        DateTimeOffset? requestedAt;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = (await new OfferSourceStore(context).FindAsync(added.Id, CancellationToken.None))!;
            Assert.NotEqual(added.ArchiveKey, row.ArchiveKey);
            requestedAt = row.RunRequestedAt;
            Assert.NotNull(requestedAt);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var key = staleKey ? added.ArchiveKey : "src-ffffffffffff";
            Assert.False(await new OfferSourceStore(context).ClearRunRequestAsync(added.Id, key, CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var listed = Assert.Single(await new OfferSourceStore(fresh).ListRunRequestsAsync(CancellationToken.None));
        Assert.Equal(added.Id, listed.Id);
        Assert.Equal(requestedAt, listed.RunRequestedAt);
    }

    // ---- #263: a Board source's read plan (AC2–AC6) ----

    private const string BoardUrl = "https://board.example.test/";
    private const string PlanA = """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?page={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""";
    private const string PlanAReordered = """
        {
          "searchOptions" : [ ],
          "items" : { "urlPath" : "$.url", "idPath" : "$.id", "itemsPath" : "$.data" },
          "paging" : { "maxPages" : 2, "step" : 1, "start" : 1 },
          "listingUrlTemplate" : "https://board.example.test/api?page={page}",
          "boardHost" : "board.example.test",
          "method" : "JsonApi"
        }
        """;
    private const string PlanB = """{"method":"Feed","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/feed.xml","paging":{"start":1,"step":1,"maxPages":1},"searchOptions":[]}""";
    private const string NotAPlan = """{"method":"JsonApi","boardHost":"board.example.test"}""";

    public static TheoryData<string?> InvalidBoardPlans => new() { null, "{not json", NotAPlan };

    [Theory]
    [MemberData(nameof(InvalidBoardPlans))]
    [Trait("Category", "Integration")]
    public async Task AddingABoardWithoutAValidReadPlanThrowsNamingReadPlanAndInsertsNothing(string? readPlan)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                new OfferSourceStore(context).AddAsync("Board", OfferSource.BoardKind, BoardUrl, null, CriteriaA, readPlan, enabled: true, CancellationToken.None));
            Assert.Equal("readPlan", error.ParamName);
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Empty(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddingABoardThroughTheOverloadWithoutAPlanThrowsNamingReadPlanAndInsertsNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                new OfferSourceStore(context).AddAsync("Board", OfferSource.BoardKind, BoardUrl, null, enabled: true, CancellationToken.None));
            Assert.Equal("readPlan", error.ParamName);
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Empty(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddingAPlanToAnotherKindThrowsNamingReadPlanAndInsertsNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                new OfferSourceStore(context).AddAsync("Feed", OfferSource.RssKind, "https://example.test/feed", null, null, PlanA, enabled: true, CancellationToken.None));
            Assert.Equal("readPlan", error.ParamName);
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Empty(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
    }

    public static TheoryData<string, string?> InvalidBoardEdits => new()
    {
        { OfferSource.BoardKind, null },
        { OfferSource.BoardKind, "{not json" },
        { OfferSource.BoardKind, NotAPlan },
        { OfferSource.RssKind, PlanA },
    };

    [Theory]
    [MemberData(nameof(InvalidBoardEdits))]
    [Trait("Category", "Integration")]
    public async Task EditingABoardWithAnInvalidOrMisplacedPlanThrowsNamingReadPlanAndChangesNothing(string kind, string? readPlan)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key, runAt) = await AddBoardWithPlanAAndResultAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                new OfferSourceStore(context).EditAsync(id, "Board", kind, BoardUrl, null, CriteriaA, readPlan, enabled: true, CancellationToken.None));
            Assert.Equal("readPlan", error.ParamName);
        }

        await AssertKeyStatusAndPlanAAsync(connectionString, key, runAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EditingABoardToRssThroughTheEditWithoutAPlanThrowsNamingReadPlanAndChangesNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key, runAt) = await AddBoardWithPlanAAndResultAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None));
            Assert.Equal("readPlan", error.ParamName);
        }

        await AssertKeyStatusAndPlanAAsync(connectionString, key, runAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangingOnlyTheReadPlanGetsAFreshKeyResetsStatusAndKeepsTheOldArchive()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, oldKey, _) = await AddBoardWithPlanAAndResultAsync(connectionString, OfferSourceFetchStatus.Failed, "http_error");
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await SeedArchiveAsync(context, oldKey);
        }

        var before = await ArchiveSnapshotAsync(connectionString, oldKey);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.BoardKind, BoardUrl, null, CriteriaA, PlanB, enabled: true, CancellationToken.None));
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal(id, row.Id);
            Assert.NotEqual(oldKey, row.ArchiveKey);
            Assert.Matches("^src-[0-9a-f]{12}$", row.ArchiveKey);
            Assert.True(SameJson(PlanB, row.ReadPlan));
            Assert.Null(row.LastRunAt);
            Assert.Null(row.LastStatus);
            Assert.Null(row.OffersRead);
            Assert.Null(row.FailureReason);
        }

        Assert.Equal(before, await ArchiveSnapshotAsync(connectionString, oldKey));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EditingWithAReorderedSamePlanKeepsTheKeyStatusAndPlan()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key, runAt) = await AddBoardWithPlanAAndResultAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.BoardKind, BoardUrl, null, CriteriaA, PlanAReordered, enabled: true, CancellationToken.None));
        }

        await AssertKeyStatusAndPlanAAsync(connectionString, key, runAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EditingABoardWithoutAPlanKeepsThePlan()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (id, key, runAt) = await AddBoardWithPlanAAndResultAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.BoardKind, BoardUrl, null, CriteriaA, enabled: true, CancellationToken.None));
        }

        await AssertKeyStatusAndPlanAAsync(connectionString, key, runAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABoardAddedWithAPlanReadsItBackFromAFreshContext()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            id = (await store.AddAsync("Board", OfferSource.BoardKind, BoardUrl, null, CriteriaA, PlanAReordered, enabled: true, CancellationToken.None)).Id;
            await store.AddAsync("Feed", OfferSource.RssKind, "https://example.test/feed", null, enabled: true, CancellationToken.None);
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(fresh);
            var rows = await store.ListAsync(CancellationToken.None);
            Assert.Equal(2, rows.Count);
            Assert.Equal(OfferSource.BoardKind, rows[0].Kind);
            Assert.True(SameJson(PlanA, rows[0].ReadPlan));
            Assert.True(SameJson(CriteriaA, rows[0].Criteria));
            Assert.Null(rows[1].ReadPlan);
            Assert.True(SameJson(PlanA, (await store.FindAsync(id, CancellationToken.None))!.ReadPlan));
        }
    }

    private static async Task<(long Id, string Key, DateTimeOffset RunAt)> AddBoardWithPlanAAndResultAsync(
        string connectionString, OfferSourceFetchStatus status = OfferSourceFetchStatus.Succeeded, string? failureReason = null)
    {
        var runAt = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var store = new OfferSourceStore(context);
        var added = await store.AddAsync("Board", OfferSource.BoardKind, BoardUrl, null, CriteriaA, PlanA, enabled: true, CancellationToken.None);
        await store.RecordFetchResultAsync(added.ArchiveKey, new OfferSourceFetchResult(runAt, status, 4, failureReason), CancellationToken.None);
        return (added.Id, added.ArchiveKey, runAt);
    }

    private static async Task AssertKeyStatusAndPlanAAsync(string connectionString, string key, DateTimeOffset runAt)
    {
        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
        Assert.Equal(key, row.ArchiveKey);
        Assert.Equal(OfferSource.BoardKind, row.Kind);
        Assert.Equal(runAt, row.LastRunAt);
        Assert.Equal(OfferSourceFetchStatus.Succeeded, row.LastStatus);
        Assert.Equal(4, row.OffersRead);
        Assert.Null(row.FailureReason);
        Assert.True(SameJson(PlanA, row.ReadPlan));
    }

    /// <summary>#293: a saved filter's id for the filter_id overloads.</summary>
    private static async Task<long> SeedSavedFilterAsync(OfferDbContext context, string name) =>
        (await new SourceFilterStore(context).AddAsync(name, "remote ok", """{"criteria":[{"id":"c1","kind":"Skill","description":".NET"}]}""", CancellationToken.None)).Id;

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddingAndEditingWithAFilterIdStoresItAndAFilterIdChangeAloneKeepsTheKeyAndStatus()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        long filterA;
        long filterB;
        string key;
        var runAt = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            filterA = await SeedSavedFilterAsync(context, "A");
            filterB = await SeedSavedFilterAsync(context, "B");
            var store = new OfferSourceStore(context);
            var added = await store.AddAsync("Board", OfferSource.JustJoinItKind, "https://example.test/api", "remote ok", CriteriaA, null, filterA, enabled: true, CancellationToken.None);
            (id, key) = (added.Id, added.ArchiveKey);
            await store.RecordFetchResultAsync(key, new OfferSourceFetchResult(runAt, OfferSourceFetchStatus.Succeeded, 4, null), CancellationToken.None);
            await SeedRunProgressAsync(store, key);
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(filterA, (await new OfferSourceStore(fresh).FindAsync(id, CancellationToken.None))!.FilterId);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.JustJoinItKind, "https://example.test/api", "remote ok", CriteriaA, null, filterB, enabled: true, CancellationToken.None));
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal((filterB, key, (DateTimeOffset?)runAt), (row.FilterId, row.ArchiveKey, row.LastRunAt));
            Assert.Equal((OfferSourceFetchStatus?)OfferSourceFetchStatus.Succeeded, row.LastStatus);
            Assert.Equal(4, row.OffersRead);
            AssertSeededRunProgress(row);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new OfferSourceStore(context).EditAsync(id, "Board", OfferSource.JustJoinItKind, "https://example.test/api", "remote ok", CriteriaB, null, null, enabled: true, CancellationToken.None));
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var row = Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None));
            Assert.Null(row.FilterId);
            Assert.NotEqual(key, row.ArchiveKey);
            Assert.Null(row.LastRunAt);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheEditOverloadsWithoutAFilterIdKeepTheStoredFilterId()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        long filter;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            filter = await SeedSavedFilterAsync(context, "A");
            id = (await new OfferSourceStore(context).AddAsync("Board", OfferSource.JustJoinItKind, "https://example.test/api", "remote ok", CriteriaA, null, filter, enabled: true, CancellationToken.None)).Id;
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new OfferSourceStore(context);
            Assert.True(await store.EditAsync(id, "Renamed", OfferSource.JustJoinItKind, "https://example.test/api", "remote ok", enabled: false, CancellationToken.None));
            Assert.True(await store.EditAsync(id, "Renamed", OfferSource.JustJoinItKind, "https://example.test/api", "remote ok", CriteriaB, enabled: false, CancellationToken.None));
            Assert.True(await store.EditAsync(id, "Renamed", OfferSource.JustJoinItKind, "https://example.test/api", "other", CriteriaA, null, enabled: true, CancellationToken.None));
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(filter, Assert.Single(await new OfferSourceStore(fresh).ListAsync(CancellationToken.None)).FilterId);
        }
    }
}
