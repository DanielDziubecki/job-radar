using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace JobRadar.Api.Tests.Storage;

/// <summary>#239: per-offer criteria checks and digest criteria marks over Postgres (AC9–AC11).</summary>
public sealed class CriteriaStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Verdicts = """[{"criterion": "c1", "verdict": "fails", "probability": 0.93}, {"criterion": "c2", "verdict": "meets", "probability": 0.8}]""";
    private const string Marks = """[{"description": "Remote work", "mark": "uncertain"}, {"description": "B2B contract", "mark": "not checked"}]""";

    private static bool SameJson(string expected, string? actual)
    {
        Assert.NotNull(actual);
        using var a = JsonDocument.Parse(expected);
        using var b = JsonDocument.Parse(actual);
        return JsonElement.DeepEquals(a.RootElement, b.RootElement);
    }

    private static async Task<long> SeedRawOfferAsync(OfferDbContext context, string externalId = "x-1")
    {
        var raw = new RawOffer("fixture", externalId, new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero), "Made-up offer https://example.test/1", new string('a', 64));
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        return raw.Id;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACriteriaCheckSavedForARawOfferReadsBackEveryValue()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var checkedAt = new DateTimeOffset(2026, 12, 29, 7, 30, 15, TimeSpan.Zero).AddTicks(1234560);
        long rawId;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            rawId = await SeedRawOfferAsync(context);
            context.OfferCriteriaChecks.Add(new OfferCriteriaCheck(rawId, new string('b', 64), CriteriaCheckOutcome.Dropped, Verdicts, "fails_high_probability", 0.000041m, checkedAt));
            await context.SaveChangesAsync();
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var check = await fresh.OfferCriteriaChecks.AsNoTracking().SingleAsync();
        Assert.Equal(rawId, check.RawOfferId);
        Assert.Equal(new string('b', 64), check.ContentHash);
        Assert.Equal(CriteriaCheckOutcome.Dropped, check.Outcome);
        Assert.True(SameJson(Verdicts, check.Verdicts));
        Assert.Equal("fails_high_probability", check.ReasonCode);
        Assert.Equal(0.000041m, check.CostUsd);
        Assert.Equal(checkedAt, check.CheckedAt);
        Assert.Equal(TimeSpan.Zero, check.CheckedAt.Offset);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADigestItemSavedWithCriteriaMarksReadsThemBackAndOneWithoutReadsNull()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var rawId = await SeedRawOfferAsync(context);
            var offer = new Offer("Engineer", "https://example.test/1", rawId);
            context.Offers.Add(offer);
            await context.SaveChangesAsync();
            var digest = new JobRadar.Core.Storage.Digest(new DateTimeOffset(2026, 12, 29, 6, 0, 0, TimeSpan.Zero), new string('c', 64));
            var snapshot = new DigestItemSnapshot("Engineer", null, "https://example.test/1", [], "Fits.", []);
            digest.Add(offer.Id, 80, snapshot, Marks);
            digest.Add(offer.Id, 70, snapshot);
            context.Digests.Add(digest);
            await context.SaveChangesAsync();
        }

        await using var fresh = PostgresContainerFixture.NewContext(connectionString);
        var items = await fresh.DigestItems.AsNoTracking().OrderBy(i => i.Position).ToListAsync();
        Assert.Equal(2, items.Count);
        Assert.True(SameJson(Marks, items[0].CriteriaMarks));
        Assert.Null(items[1].CriteriaMarks);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACriteriaCheckForAMissingRawOfferIsRejectedByTheForeignKey()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            "INSERT INTO offer_criteria_checks (raw_offer_id, content_hash, outcome, checked_at) VALUES (999, repeat('a', 64), 'Checked', now());"));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        Assert.Equal(0L, await CheckCountAsync(connectionString));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondCriteriaCheckForTheSameRawOfferIsRejectedByTheKey()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        long rawId;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            rawId = await SeedRawOfferAsync(context);
        }

        var insert = $"INSERT INTO offer_criteria_checks (raw_offer_id, content_hash, outcome, checked_at) VALUES ({rawId}, repeat('a', 64), 'Checked', now());";
        await ExecuteAsync(connectionString, insert);
        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connectionString, insert));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.Equal(1L, await CheckCountAsync(connectionString));
    }

    [Fact]
    public void ADigestItemWithCriteriaMarksThatAreNotJsonIsRejected()
    {
        var digest = new JobRadar.Core.Storage.Digest(new DateTimeOffset(2026, 12, 29, 6, 0, 0, TimeSpan.Zero), new string('c', 64));
        var snapshot = new DigestItemSnapshot("Engineer", null, "https://example.test/1", [], "Fits.", []);

        Assert.Throws<ArgumentException>(() => digest.Add(1, 80, snapshot, "uncertain: remote"));
        Assert.Empty(digest.Items);
    }

    [Fact]
    public void ACriteriaCheckWithVerdictsThatAreNotJsonIsRejected()
    {
        Assert.Throws<ArgumentException>(() =>
            new OfferCriteriaCheck(1, new string('a', 64), CriteriaCheckOutcome.Checked, "meets", null, null, new DateTimeOffset(2026, 12, 29, 6, 0, 0, TimeSpan.Zero)));
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { new NpgsqlBatchCommand(sql) } };
        await batch.ExecuteNonQueryAsync();
    }

    private static async Task<long> CheckCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM offer_criteria_checks", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }
}
