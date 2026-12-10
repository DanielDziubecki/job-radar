using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace JobRadar.Api.Tests.Storage;

public sealed class NormalizedOfferStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Hash = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
    private static readonly DateTimeOffset FetchedAt = new(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FullOfferWithThreeSalaryRangesRoundTripsEveryFieldInOrder()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var rawId = await SaveRawOfferAsync(connectionString, "fixture", "A1");
        var dedupGroupId = Guid.Parse("4f0c1f7e-3b8a-4d55-9a57-0d2f6f1e8c11");

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            context.Offers.Add(new Offer("Senior .NET / AI Engineer", "https://example.test/offers/a1", rawId)
            {
                Company = "Przykładowa Sp. z o.o.",
                Seniority = "senior",
                ContractTypes = ["B2B", "UoP"],
                SalaryRanges =
                [
                    new SalaryRange("B2B", 180.50m, 220.75m, "PLN", SalaryPeriod.Hour),
                    new SalaryRange("UoP", 20000m, 26000m, "PLN", SalaryPeriod.Month),
                    new SalaryRange("B2B", 5000m, null, "EUR", SalaryPeriod.Month),
                ],
                WorkMode = "hybrid",
                Locations = ["Warszawa", "Kraków"],
                RequiredSkills = ["C#", ".NET", "PostgreSQL"],
                NiceToHaveSkills = ["Python", "LangGraph"],
                PostedDate = new DateOnly(2026, 12, 9),
                DedupGroupId = dedupGroupId,
            });
            await context.SaveChangesAsync();
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var offer = await fresh.Offers.Include(o => o.SalaryRanges).SingleAsync();
        Assert.Equal("Senior .NET / AI Engineer", offer.Title);
        Assert.Equal("https://example.test/offers/a1", offer.Url);
        Assert.Equal("Przykładowa Sp. z o.o.", offer.Company);
        Assert.Equal("senior", offer.Seniority);
        Assert.Equal(["B2B", "UoP"], offer.ContractTypes);
        Assert.Equal("hybrid", offer.WorkMode);
        Assert.Equal(["Warszawa", "Kraków"], offer.Locations);
        Assert.Equal(["C#", ".NET", "PostgreSQL"], offer.RequiredSkills);
        Assert.Equal(["Python", "LangGraph"], offer.NiceToHaveSkills);
        Assert.Equal(new DateOnly(2026, 12, 9), offer.PostedDate);
        Assert.Equal(dedupGroupId, offer.DedupGroupId);
        Assert.Equal(rawId, offer.RawOfferId);
        var raw = await fresh.RawOffers.SingleAsync(r => r.Id == offer.RawOfferId);
        Assert.Equal(("fixture", "A1"), (raw.Source, raw.ExternalId));

        var ranges = offer.SalaryRanges.OrderBy(r => r.Position).ToList();
        Assert.Equal(3, ranges.Count);
        AssertRange(ranges[0], "B2B", 180.50m, 220.75m, "PLN", SalaryPeriod.Hour);
        AssertRange(ranges[1], "UoP", 20000m, 26000m, "PLN", SalaryPeriod.Month);
        AssertRange(ranges[2], "B2B", 5000m, null, "EUR", SalaryPeriod.Month);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MinimalOfferRoundTripsNullOptionalFieldsAndEmptyLists()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var rawId = await SaveRawOfferAsync(connectionString, "fixture", "A1");

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            context.Offers.Add(new Offer("Junior Tester", "https://example.test/offers/min", rawId));
            await context.SaveChangesAsync();
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var offer = await fresh.Offers.Include(o => o.SalaryRanges).SingleAsync();
        Assert.Equal("Junior Tester", offer.Title);
        Assert.Equal("https://example.test/offers/min", offer.Url);
        Assert.Equal(rawId, offer.RawOfferId);
        Assert.Null(offer.Company);
        Assert.Null(offer.Seniority);
        Assert.Null(offer.WorkMode);
        Assert.Null(offer.PostedDate);
        Assert.Null(offer.DedupGroupId);
        Assert.Empty(offer.ContractTypes);
        Assert.Empty(offer.Locations);
        Assert.Empty(offer.RequiredSkills);
        Assert.Empty(offer.NiceToHaveSkills);
        Assert.NotNull(offer.SalaryRanges);
        Assert.Empty(offer.SalaryRanges);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OfferForAMissingRawOfferFailsWithForeignKeyViolationAndChangesNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var rawId = await SaveOfferWithOneRangeAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            context.Offers.Add(new Offer("Orphan", "https://example.test/offers/orphan", rawId + 1000)
            {
                SalaryRanges = [new SalaryRange("B2B", 100m, 120m, "PLN", SalaryPeriod.Hour)],
            });
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }

        await AssertOneOfferAndOneRangeAsync(connectionString);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SecondOfferForTheSameRawOfferFailsWithUniqueViolationAndChangesNothing()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var rawId = await SaveOfferWithOneRangeAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            context.Offers.Add(new Offer("Second", "https://example.test/offers/second", rawId)
            {
                SalaryRanges = [new SalaryRange("B2B", 100m, 120m, "PLN", SalaryPeriod.Hour)],
            });
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }

        await AssertOneOfferAndOneRangeAsync(connectionString);
    }

    private static void AssertRange(SalaryRange range, string contractType, decimal min, decimal? max, string currency, SalaryPeriod period)
    {
        Assert.Equal(contractType, range.ContractType);
        Assert.Equal(min, range.Min);
        Assert.Equal(min.ToString(System.Globalization.CultureInfo.InvariantCulture), range.Min.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(max, range.Max);
        Assert.Equal(currency, range.Currency);
        Assert.Equal(period, range.Period);
    }

    private static async Task<long> SaveRawOfferAsync(string connectionString, string source, string externalId)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var raw = new RawOffer(source, externalId, FetchedAt, "payload", Hash);
        await new RawOfferStore(context).AddAsync(raw, CancellationToken.None);
        return raw.Id;
    }

    private static async Task<long> SaveOfferWithOneRangeAsync(string connectionString)
    {
        var rawId = await SaveRawOfferAsync(connectionString, "fixture", "A1");
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        context.Offers.Add(new Offer("First", "https://example.test/offers/first", rawId)
        {
            SalaryRanges = [new SalaryRange("UoP", 15000m, 18000m, "PLN", SalaryPeriod.Month)],
        });
        await context.SaveChangesAsync();
        return rawId;
    }

    private static async Task AssertOneOfferAndOneRangeAsync(string connectionString)
    {
        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        Assert.Equal(1, await fresh.Offers.CountAsync());
        Assert.Equal(1, await fresh.SalaryRanges.CountAsync());
    }
}
