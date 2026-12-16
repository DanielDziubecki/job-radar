using JobRadar.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace JobRadar.Api.Tests.Storage;

public sealed class MigrationReversibilityTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly string[] OfferTables = ["offer_embeddings", "offer_extractions", "offer_salary_ranges", "offers", "raw_offers"];
    private static readonly string[] ExtractionTables = ["offer_extractions", "offer_salary_ranges", "offers", "raw_offers"];
    private static readonly string[] InitialTables = ["offer_salary_ranges", "offers", "raw_offers"];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InitialMigrationOnEmptyTablesRevertsToNothingAndAppliesAgain()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(0, await context.RawOffers.CountAsync());
            Assert.Equal(0, await context.Offers.CountAsync());
            Assert.Equal(0, await context.SalaryRanges.CountAsync());
            Assert.Equal(0, await context.OfferExtractions.CountAsync());
            Assert.Equal(0, await context.OfferEmbeddings.CountAsync());

            await context.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase);
        }

        Assert.Empty(await OfferTablesPresentAsync(connectionString));
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Empty(await context.Database.GetAppliedMigrationsAsync());
        }

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.Database.MigrateAsync();
        }

        Assert.Equal(OfferTables, await OfferTablesPresentAsync(connectionString));
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(3, (await context.Database.GetAppliedMigrationsAsync()).Count());
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOfferExtractionsDropsOnlyTheExtractionStateAndReapplyingKeepsTheOfferRows()
    {
        // Scoped to its own target schema: the database starts at AddOfferExtractions, not at the latest migration.
        var connectionString = await postgres.CreateEmptyDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOfferExtractions");
        }

        Assert.Equal(ExtractionTables, await OfferTablesPresentAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        var before = await OfferRowsAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("InitialOfferStorage");
        }

        Assert.Equal(InitialTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await OfferRowsAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOfferExtractions");
        }

        Assert.Equal(ExtractionTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await OfferRowsAsync(connectionString));
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(0, await context.OfferExtractions.CountAsync());
            Assert.Equal(2, (await context.Database.GetAppliedMigrationsAsync()).Count());
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOfferEmbeddingsDropsOnlyTheEmbeddingsAndReapplyingKeepsTheOtherFourTables()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        var before = await PreservedRowsAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOfferExtractions");
        }

        Assert.Equal(ExtractionTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await PreservedRowsAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.Database.MigrateAsync();
        }

        Assert.Equal(OfferTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await PreservedRowsAsync(connectionString));
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(0, await context.OfferEmbeddings.CountAsync());
            Assert.Equal(3, (await context.Database.GetAppliedMigrationsAsync()).Count());
        }
    }

    private static async Task SeedEmbeddingAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO offer_embeddings (offer_id, model, text_hash, vector, embedded_at) VALUES (1, 'fake/embed-a', repeat('b', 64), '{0.5,0.25}', now());",
            connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every column of every row of the four tables AddOfferEmbeddings must keep, offer_extractions included.</summary>
    private static async Task<List<string>> PreservedRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'raw ' || to_jsonb(r)::text FROM raw_offers r
            UNION ALL SELECT 'offer ' || to_jsonb(o)::text FROM offers o
            UNION ALL SELECT 'range ' || to_jsonb(s)::text FROM offer_salary_ranges s
            UNION ALL SELECT 'extraction ' || to_jsonb(e)::text FROM offer_extractions e
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        Assert.Equal(4, rows.Count);
        return rows;
    }

    private static async Task SeedAllFourTablesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO raw_offers (id, source, external_id, fetched_at, payload, content_hash)
                VALUES (1, 'fixture', 'x-1', now(), 'Made-up offer https://example.test/1', repeat('a', 64));
            INSERT INTO offers (id, raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills)
                VALUES (1, 1, 'Engineer', 'https://example.test/1', '{B2B}', '{}', '{C#}', '{}');
            INSERT INTO offer_salary_ranges (id, offer_id, position, contract_type, min, max, currency, period)
                VALUES (1, 1, 0, 'B2B', 180, 220, 'PLN', 'Hour');
            INSERT INTO offer_extractions (raw_offer_id, content_hash, status, attempts, cost_usd, extracted_at)
                VALUES (1, repeat('a', 64), 'Succeeded', 1, 0.001, now());
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> OfferRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'raw ' || id || ' ' || source || ' ' || external_id || ' ' || payload || ' ' || content_hash FROM raw_offers
            UNION ALL SELECT 'offer ' || id || ' ' || raw_offer_id || ' ' || title || ' ' || url || ' ' || array_to_string(contract_types, '|') FROM offers
            UNION ALL SELECT 'range ' || id || ' ' || offer_id || ' ' || position || ' ' || contract_type || ' ' || min || ' ' || coalesce(max::text, '') || ' ' || currency || ' ' || period FROM offer_salary_ranges
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        Assert.Equal(3, rows.Count);
        return rows;
    }

    private static async Task<List<string>> OfferTablesPresentAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_name = ANY(@names) ORDER BY table_name",
            connection);
        command.Parameters.AddWithValue("names", OfferTables);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }
}
