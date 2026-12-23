using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Api.Tests.Storage;

/// <summary>#290: the saved filter store over Postgres (AC5, AC6, AC8, AC9).</summary>
public sealed class SourceFilterStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Criteria = """{"criteria": [{"id": "c1", "kind": "Skill", "description": ".NET"}, {"id": "c2", "kind": "Contract", "description": "B2B"}]}""";

    private const string CriteriaWithBoardField =
        """{"criteria": [{"id": "c1", "kind": "Skill", "description": ".NET", "boardField": {"name": "categories", "value": "net", "coversFully": true}}]}""";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAddedAndRenamedFilterIsListedWithItsNewNameSentenceCriteriaAndNoSources()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new SourceFilterStore(context);
            id = (await store.AddAsync("Remote .NET", "Remote .NET, B2B", Criteria, CancellationToken.None)).Id;
            Assert.True(await store.RenameAsync(id, "Remote .NET jobs", CancellationToken.None));
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var listing = Assert.Single(await new SourceFilterStore(fresh).ListAsync(CancellationToken.None));
            Assert.Equal(id, listing.Filter.Id);
            Assert.Equal("Remote .NET jobs", listing.Filter.Name);
            Assert.Equal("Remote .NET, B2B", listing.Filter.Sentence);
            Assert.Equal(
                new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Skill, ".NET"), new SourceCriterion("c2", SourceCriterionKind.Contract, "B2B")]),
                SourceCriteria.FromJson(listing.Filter.Criteria));
            Assert.True(listing.Filter.UpdatedAt >= listing.Filter.CreatedAt);
            Assert.Empty(listing.Sources);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TwoFiltersWithTheSameNameAreBothStored()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new SourceFilterStore(context);
            await store.AddAsync("Remote", "Remote .NET", Criteria, CancellationToken.None);
            await store.AddAsync("Remote", "Remote Python", Criteria, CancellationToken.None);
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var listings = await new SourceFilterStore(fresh).ListAsync(CancellationToken.None);
        Assert.Equal(["Remote", "Remote"], listings.Select(l => l.Filter.Name));
        Assert.Equal(["Remote .NET", "Remote Python"], listings.Select(l => l.Filter.Sentence));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASourcePointingToAFilterAppearsInThatFiltersSourceList()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (used, unused, sourceId) = await SeedFilterUsedByASourceAsync(connectionString);

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var listings = await new SourceFilterStore(fresh).ListAsync(CancellationToken.None);
        Assert.Equal([new SourceFilterUser(sourceId, "JJ remote")], listings.Single(l => l.Filter.Id == used).Sources);
        Assert.Empty(listings.Single(l => l.Filter.Id == unused).Sources);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemovingAFilterASourceUsesIsRefusedAndReturnsTheSources()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (used, _, sourceId) = await SeedFilterUsedByASourceAsync(connectionString);

        SourceFilterRemoval removal;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            removal = await new SourceFilterStore(context).RemoveAsync(used, CancellationToken.None);
        }

        Assert.Equal(SourceFilterRemovalOutcome.InUse, removal.Outcome);
        Assert.Equal([new SourceFilterUser(sourceId, "JJ remote")], removal.Sources);
        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.True(await fresh.SourceFilters.AnyAsync(f => f.Id == used));
        Assert.Equal(used, (await fresh.OfferSources.AsNoTracking().SingleAsync(s => s.Id == sourceId)).FilterId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemovingAnUnusedFilterDeletesIt()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (used, unused, _) = await SeedFilterUsedByASourceAsync(connectionString);

        SourceFilterRemoval removal;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            removal = await new SourceFilterStore(context).RemoveAsync(unused, CancellationToken.None);
        }

        Assert.Equal(SourceFilterRemovalOutcome.Removed, removal.Outcome);
        Assert.Empty(removal.Sources);
        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Equal([used], await fresh.SourceFilters.Select(f => f.Id).ToListAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemovingAnUnknownFilterReturnsNotFoundAndDeletesNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var (used, unused, _) = await SeedFilterUsedByASourceAsync(connectionString);

        SourceFilterRemoval removal;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            removal = await new SourceFilterStore(context).RemoveAsync(unused + 1000, CancellationToken.None);
        }

        Assert.Equal(SourceFilterRemovalOutcome.NotFound, removal.Outcome);
        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Equal([used, unused], await fresh.SourceFilters.OrderBy(f => f.Id).Select(f => f.Id).ToListAsync());
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(CriteriaWithBoardField)]
    [InlineData("not json")]
    [InlineData("""{"criteria": [{"id": "c1"}]}""")]
    public async Task AddingCriteriaWithABoardFieldOrInvalidCriteriaIsRefusedAndStoresNothing(string criteria)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => new SourceFilterStore(context).AddAsync("Remote", "Remote .NET", criteria, CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Equal(0, await fresh.SourceFilters.CountAsync());
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task AddingABlankNameOrSentenceIsRefusedAndStoresNothing(string? blank)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new SourceFilterStore(context);
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.AddAsync(blank!, "Remote .NET", Criteria, CancellationToken.None));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.AddAsync("Remote", blank!, Criteria, CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Equal(0, await fresh.SourceFilters.CountAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddingANameOverOneHundredCharactersIsRefusedAndStoresNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await Assert.ThrowsAsync<ArgumentException>(() => new SourceFilterStore(context).AddAsync(new string('n', 101), "Remote .NET", Criteria, CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Equal(0, await fresh.SourceFilters.CountAsync());
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("101")]
    public async Task RenamingToABlankOrTooLongNameIsRefusedAndKeepsTheName(string name)
    {
        var newName = name == "101" ? new string('n', 101) : name;
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var store = new SourceFilterStore(context);
            id = (await store.AddAsync("Remote", "Remote .NET", Criteria, CancellationToken.None)).Id;
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => new SourceFilterStore(context).RenameAsync(id, newName, CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Equal("Remote", (await fresh.SourceFilters.SingleAsync()).Name);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenamingAnUnknownFilterReturnsFalse()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var context = PostgresContainerFixture.NewContext(connectionString);

        Assert.False(await new SourceFilterStore(context).RenameAsync(4242, "Remote", CancellationToken.None));
        Assert.Equal(0, await context.SourceFilters.CountAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReplacingTheSentenceStoresTheNewSentenceAndCanonicalCriteriaAndKeepsTheName()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            id = (await new SourceFilterStore(context).AddAsync("Remote", "Remote .NET", Criteria, CancellationToken.None)).Id;
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.True(await new SourceFilterStore(context).ReplaceSentenceAsync(
                id, "Python in Kraków", """{ "criteria": [ {"description": "Python", "kind": "Skill", "id": "c1"} ] }""", CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var stored = await fresh.SourceFilters.SingleAsync();
        Assert.Equal(("Remote", "Python in Kraków"), (stored.Name, stored.Sentence));
        Assert.Equal(new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Skill, "Python")]), SourceCriteria.FromJson(stored.Criteria));
        Assert.DoesNotContain("boardField", stored.Criteria, StringComparison.Ordinal);
        Assert.True(stored.UpdatedAt >= stored.CreatedAt);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("   ", Criteria)]
    [InlineData("", Criteria)]
    [InlineData("Python in Kraków", CriteriaWithBoardField)]
    [InlineData("Python in Kraków", "not json")]
    public async Task ReplacingWithABlankSentenceOrBoardFieldOrInvalidCriteriaIsRefusedAndKeepsTheRow(string sentence, string criteria)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            id = (await new SourceFilterStore(context).AddAsync("Remote", "Remote .NET", Criteria, CancellationToken.None)).Id;
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => new SourceFilterStore(context).ReplaceSentenceAsync(id, sentence, criteria, CancellationToken.None));
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var stored = await fresh.SourceFilters.SingleAsync();
        Assert.Equal("Remote .NET", stored.Sentence);
        Assert.Equal(SourceCriteria.FromJson(Criteria), SourceCriteria.FromJson(stored.Criteria));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReplacingTheSentenceOfAnUnknownFilterReturnsFalse()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using var context = PostgresContainerFixture.NewContext(connectionString);

        Assert.False(await new SourceFilterStore(context).ReplaceSentenceAsync(4242, "Remote .NET", Criteria, CancellationToken.None));
        Assert.Equal(0, await context.SourceFilters.CountAsync());
    }

    /// <summary>Two saved filters, the first used by one justjoin.it source (linked in SQL, as no store links yet).</summary>
    private static async Task<(long Used, long Unused, long SourceId)> SeedFilterUsedByASourceAsync(string connectionString)
    {
        long used, unused, sourceId;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var filters = new SourceFilterStore(context);
            used = (await filters.AddAsync("Remote .NET", "Remote .NET, B2B", Criteria, CancellationToken.None)).Id;
            unused = (await filters.AddAsync("Python", "Python in Kraków", Criteria, CancellationToken.None)).Id;
            sourceId = (await new OfferSourceStore(context).AddAsync(
                "JJ remote", OfferSource.JustJoinItKind, "https://example.test/api", "Remote .NET, B2B", CriteriaWithBoardField, enabled: true, CancellationToken.None)).Id;
            await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE offer_sources SET filter_id = {used} WHERE id = {sourceId}");
        }

        return (used, unused, sourceId);
    }
}
