using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace JobRadar.Api.Tests.Storage;

public sealed class RawOfferStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string PolishPayload = "{\n  \"title\": \"Zażółć gęślą jaźń\",\r\n  \"body\": \"Linia 2\\nZAŻÓŁĆ GĘŚLĄ JAŹŃ\"\n}\n";
    private const string Hash = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
    private const string OtherHash = "60303ae22b998861bce3b28f33eec1be758a213c86c93c076dbe9f558c11c752";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RawOfferRoundTripsEveryFieldWithPayloadBytesAndMicrosecondUtcTimestamp()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var fetchedAt = new DateTimeOffset(2026, 12, 10, 6, 15, 42, TimeSpan.Zero).AddTicks(1234560);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var result = await new RawOfferStore(context).AddAsync(
                new RawOffer("fixture", "A1", fetchedAt, PolishPayload, Hash), CancellationToken.None);
            Assert.Equal(RawOfferAddResult.Inserted, result);
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var stored = await fresh.RawOffers.SingleAsync();
        Assert.Equal("fixture", stored.Source);
        Assert.Equal("A1", stored.ExternalId);
        Assert.Equal(fetchedAt, stored.FetchedAt);
        Assert.Equal(TimeSpan.Zero, stored.FetchedAt.Offset);
        Assert.Equal(fetchedAt.UtcTicks, stored.FetchedAt.UtcTicks);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(PolishPayload), System.Text.Encoding.UTF8.GetBytes(stored.Payload));
        Assert.Equal(Hash, stored.ContentHash);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddingAnExistingSourceAndExternalIdReportsAlreadyExistedAndKeepsTheOriginalRow()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var fetchedAt = new DateTimeOffset(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new RawOfferStore(context).AddAsync(
                new RawOffer("fixture", "A1", fetchedAt, "original payload", Hash), CancellationToken.None);
        }

        RawOfferAddResult second;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            second = await new RawOfferStore(context).AddAsync(
                new RawOffer("fixture", "A1", fetchedAt.AddHours(1), "changed payload", OtherHash), CancellationToken.None);
        }

        Assert.Equal(RawOfferAddResult.AlreadyExisted, second);
        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var rows = await fresh.RawOffers.Where(r => r.Source == "fixture" && r.ExternalId == "A1").ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal("original payload", row.Payload);
        Assert.Equal(Hash, row.ContentHash);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SameExternalIdUnderAnotherSourceIsInsertedAsASecondRow()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var fetchedAt = new DateTimeOffset(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new RawOfferStore(context).AddAsync(
                new RawOffer("fixture", "A1", fetchedAt, "first", Hash), CancellationToken.None);
        }

        RawOfferAddResult result;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            result = await new RawOfferStore(context).AddAsync(
                new RawOffer("other", "A1", fetchedAt, "second", OtherHash), CancellationToken.None);
        }

        Assert.Equal(RawOfferAddResult.Inserted, result);
        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Equal(2, await fresh.RawOffers.CountAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DirectDuplicateInsertBypassingTheStoreFailsWithUniqueViolation()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var fetchedAt = new DateTimeOffset(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await new RawOfferStore(context).AddAsync(
                new RawOffer("fixture", "A1", fetchedAt, "first", Hash), CancellationToken.None);
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            context.RawOffers.Add(new RawOffer("fixture", "A1", fetchedAt, "duplicate", OtherHash));
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            var postgresError = Assert.IsType<PostgresException>(error.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, postgresError.SqlState);
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Equal(1, await fresh.RawOffers.CountAsync());
    }
}
