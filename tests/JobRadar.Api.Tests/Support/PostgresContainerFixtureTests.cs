using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// #394: CreateMigratedDatabaseAsync copies a template migrated once per container; each copy is its own database at the
/// newest migration. CreateEmptyDatabaseAsync and CreateDatabaseMigratedToAsync still build their databases themselves.
/// #395: every fixture instance in a test process shares one container and one template.
/// </summary>
public sealed class PostgresContainerFixtureTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly DateTimeOffset FetchedAt = new(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TwoCallsReturnSeparateTestDatabasesAtTheNewestMigrationWithTheSamePoolSettings()
    {
        var first = await postgres.CreateMigratedDatabaseAsync();
        var second = await postgres.CreateMigratedDatabaseAsync();

        var a = new NpgsqlConnectionStringBuilder(first);
        var b = new NpgsqlConnectionStringBuilder(second);
        Assert.NotEqual(a.Database, b.Database);
        foreach (var builder in new[] { a, b })
        {
            Assert.StartsWith("test_", builder.Database, StringComparison.Ordinal);
            Assert.Equal(2, builder.ConnectionIdleLifetime);
            Assert.Equal(1, builder.ConnectionPruningInterval);
        }

        foreach (var connectionString in new[] { first, second })
        {
            await using var context = PostgresContainerFixture.NewContext(connectionString);
            Assert.Equal(CompiledMigrationCount, (await context.Database.GetAppliedMigrationsAsync()).Count());
            Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARowWrittenInOneCopyIsNotVisibleInAnotherOrInALaterCopy()
    {
        var first = await postgres.CreateMigratedDatabaseAsync();
        var second = await postgres.CreateMigratedDatabaseAsync();

        await using (var context = PostgresContainerFixture.NewContext(first))
        {
            context.RawOffers.Add(new RawOffer("fixture", "A1", FetchedAt, "Made-up payload", new string('a', 64)));
            await context.SaveChangesAsync();
        }

        var third = await postgres.CreateMigratedDatabaseAsync();
        Assert.Equal(1, await RawOfferCountAsync(first));
        Assert.Equal(0, await RawOfferCountAsync(second));
        Assert.Equal(0, await RawOfferCountAsync(third));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MigrationsRunOncePerContainerHoweverManyDatabasesAreCreated()
    {
        for (var i = 0; i < 4; i++)
        {
            await postgres.CreateMigratedDatabaseAsync();
        }

        Assert.Equal(1, PostgresContainerFixture.TemplateBuilds);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AVectorWrittenThroughTheContextOnACopySucceeds()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var raw = new RawOffer("fixture", "V1", FetchedAt, "Made-up payload", new string('a', 64));
            context.RawOffers.Add(raw);
            await context.SaveChangesAsync();
            var offer = new Offer("Fictional Offer", "https://example.test/v1", raw.Id);
            context.Offers.Add(offer);
            await context.SaveChangesAsync();
            var vector = new float[OfferEmbedding.SearchDimensions];
            vector[0] = 1f;
            context.OfferEmbeddings.Add(new OfferEmbedding(offer.Id, "fake/embed-a", new string('b', 64), vector, FetchedAt));
            await context.SaveChangesAsync();
            var nearest = await context.NearestOfferIdsAsync("fake/embed-a", new Vector(vector), 1);
            Assert.Equal([offer.Id], nearest);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EmptyAndPartlyMigratedDatabasesStillApplyTheirOwnMigrations()
    {
        await postgres.CreateMigratedDatabaseAsync();

        var empty = await postgres.CreateEmptyDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(empty))
        {
            Assert.Empty(await context.Database.GetAppliedMigrationsAsync());
        }

        var partly = await postgres.CreateDatabaseMigratedToAsync("AddDigests");
        await using (var context = PostgresContainerFixture.NewContext(partly))
        {
            var applied = (await context.Database.GetAppliedMigrationsAsync()).ToList();
            Assert.EndsWith("_AddDigests", applied[^1], StringComparison.Ordinal);
            Assert.NotEmpty(await context.Database.GetPendingMigrationsAsync());
        }

        Assert.Equal(1, PostgresContainerFixture.TemplateBuilds);
    }

    // ---- #395: one container and one template per test process --------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SeparateFixtureInstancesReachTheSameServer()
    {
        var other = new PostgresContainerFixture();

        var mine = new NpgsqlConnectionStringBuilder(await postgres.GetConnectionStringAsync());
        var theirs = new NpgsqlConnectionStringBuilder(await other.GetConnectionStringAsync());

        Assert.Equal(mine.Host, theirs.Host);
        Assert.Equal(mine.Port, theirs.Port);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DisposingOneFixtureInstanceLeavesTheSharedContainerRunning()
    {
        var finishedClass = new PostgresContainerFixture();
        await finishedClass.CreateMigratedDatabaseAsync();

        await finishedClass.DisposeAsync();

        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        Assert.Equal(0, await RawOfferCountAsync(connectionString));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DatabasesFromDifferentFixtureInstancesAreSeparate()
    {
        var other = new PostgresContainerFixture();
        var first = await postgres.CreateMigratedDatabaseAsync();
        var second = await other.CreateMigratedDatabaseAsync();

        await using (var context = PostgresContainerFixture.NewContext(first))
        {
            context.RawOffers.Add(new RawOffer("fixture", "S1", FetchedAt, "Made-up payload", new string('a', 64)));
            await context.SaveChangesAsync();
        }

        Assert.NotEqual(new NpgsqlConnectionStringBuilder(first).Database, new NpgsqlConnectionStringBuilder(second).Database);
        Assert.Equal(1, await RawOfferCountAsync(first));
        Assert.Equal(0, await RawOfferCountAsync(second));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConcurrentFirstCallsFromSeparateFixtureInstancesEachGetAFullyMigratedDatabase()
    {
        var fixtures = Enumerable.Range(0, 8).Select(_ => new PostgresContainerFixture()).ToList();

        var connectionStrings = await Task.WhenAll(fixtures.Select(fixture => fixture.CreateMigratedDatabaseAsync()));

        Assert.Equal(8, connectionStrings.Select(c => new NpgsqlConnectionStringBuilder(c).Database).Distinct().Count());
        foreach (var connectionString in connectionStrings)
        {
            await using var context = PostgresContainerFixture.NewContext(connectionString);
            Assert.Equal(CompiledMigrationCount, (await context.Database.GetAppliedMigrationsAsync()).Count());
        }

        Assert.Equal(1, PostgresContainerFixture.TemplateBuilds);
    }

    private static int CompiledMigrationCount
    {
        get
        {
            using var context = PostgresContainerFixture.NewContext("Host=localhost;Database=unused");
            return context.Database.GetMigrations().Count();
        }
    }

    private static async Task<int> RawOfferCountAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.RawOffers.CountAsync();
    }
}
