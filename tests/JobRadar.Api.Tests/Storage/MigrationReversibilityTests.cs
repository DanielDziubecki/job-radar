using JobRadar.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace JobRadar.Api.Tests.Storage;

public sealed class MigrationReversibilityTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly string[] OfferTables = ["offer_salary_ranges", "offers", "raw_offers"];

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
            Assert.Single(await context.Database.GetAppliedMigrationsAsync());
        }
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
