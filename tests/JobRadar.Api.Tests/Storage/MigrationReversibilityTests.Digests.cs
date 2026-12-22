using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Pgvector;

namespace JobRadar.Api.Tests.Storage;

/// <summary>The digest tables, the snapshot columns and the feedback.</summary>
public sealed partial class MigrationReversibilityTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddDigestsDropsOnlyTheDigestTablesAndReapplyingRecreatesThemEmpty()
    {
        // Scoped to its own target schema: the database is at AddDigests, not at the latest migration.
        var connectionString = await postgres.CreateEmptyDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddDigests");
        }

        Assert.Equal(DigestTables, await OfferTablesPresentAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        Assert.Equal((1L, 1L), (await CountAsync(connectionString, "digests"), await CountAsync(connectionString, "digest_items")));
        var before = await SixTableRowsAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOfferScores");
        }

        Assert.Equal(ScoreTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await SixTableRowsAsync(connectionString));
        Assert.Equal(4, await HistoryCountAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddDigests");
        }

        Assert.Equal(DigestTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await SixTableRowsAsync(connectionString));
        Assert.Equal((0L, 0L), (await CountAsync(connectionString, "digests"), await CountAsync(connectionString, "digest_items")));
        Assert.Equal(5, await HistoryCountAsync(connectionString));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOfferListedInADigestCannotBeDeleted()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await SeedAllFourTablesAsync(connectionString);
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);

        var error = await Assert.ThrowsAsync<PostgresException>(() => DeleteOfferAsync(connectionString));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        Assert.Equal(1L, await CountAsync(connectionString, "offers"));
        Assert.Equal(1L, await CountAsync(connectionString, "digest_items"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TwoItemsAtTheSamePositionOfOneDigestAreRejected()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await SeedAllFourTablesAsync(connectionString);
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);

        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => SeedDigestItemAsync(connectionString, digestId: 1, position: 1));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        await SeedDigestItemAsync(connectionString, digestId: 1, position: 2);
        Assert.Equal(2L, await CountAsync(connectionString, "digest_items"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletingADigestDeletesItsItems()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await SeedAllFourTablesAsync(connectionString);
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);

        await ExecuteAsync(connectionString, "DELETE FROM digests WHERE id = 1;");

        Assert.Equal(0L, await CountAsync(connectionString, "digest_items"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddDigestFeedbackDropsOnlyTheFeedbackAndReapplyingRecreatesItEmpty()
    {
        var connectionString = await postgres.CreateEmptyDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddDigests");
        }

        Assert.Equal(DigestTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(5, await HistoryCountAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        var before = await EightTableRowsAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddDigestFeedback");
        }

        Assert.Equal(FeedbackTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(6, await HistoryCountAsync(connectionString));
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");
        Assert.Equal(["1 Up"], await FeedbackRowsAsync(connectionString));
        Assert.Equal(before, await EightTableRowsAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddDigests");
        }

        Assert.Equal(DigestTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await EightTableRowsAsync(connectionString));
        Assert.Equal(5, await HistoryCountAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddDigestFeedback");
        }

        Assert.Equal(FeedbackTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await EightTableRowsAsync(connectionString));
        Assert.Empty(await FeedbackRowsAsync(connectionString));
        Assert.Equal(6, await HistoryCountAsync(connectionString));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletingADigestDeletesItsItemsFeedback()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await SeedAllFourTablesAsync(connectionString);
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Down");

        await ExecuteAsync(connectionString, "DELETE FROM digests WHERE id = 1;");

        Assert.Empty(await FeedbackRowsAsync(connectionString));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondFeedbackRowForTheSameDigestItemIsRejected()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await SeedAllFourTablesAsync(connectionString);
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");

        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Down"));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        Assert.Equal(["1 Up"], await FeedbackRowsAsync(connectionString));
    }

    // ---- #65 AC1: AddDigestItemSnapshots adds and drops only the six snapshot columns ----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddDigestItemSnapshotsDropsOnlyTheSnapshotColumnsAndReapplyingKeepsEveryRow()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddOwnerProfile");
        Assert.Equal(8, await HistoryCountAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");
        await SeedCostApprovalAsync(connectionString);
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (1, 'Small fictional teams.', repeat('e', 64), now());");
        var schemaBefore = await SchemaColumnsAsync(connectionString);
        var othersBefore = await NonItemRowsAsync(connectionString);
        var itemsBefore = await OriginalDigestItemRowsAsync(connectionString);
        Assert.Single(itemsBefore);

        await MigrateToAsync(connectionString, "AddDigestItemSnapshots");

        Assert.Equal(9, await HistoryCountAsync(connectionString));
        Assert.Equal(SnapshotColumns, await SnapshotColumnsAsync(connectionString));
        Assert.Equal(["null null null null null null"], await SnapshotValuesAsync(connectionString));
        Assert.Equal(itemsBefore, await OriginalDigestItemRowsAsync(connectionString));
        Assert.Equal(othersBefore, await NonItemRowsAsync(connectionString));

        await MigrateToAsync(connectionString, "AddOwnerProfile");

        Assert.Equal(8, await HistoryCountAsync(connectionString));
        Assert.Empty(await SnapshotColumnsAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(itemsBefore, await OriginalDigestItemRowsAsync(connectionString));
        Assert.Equal(othersBefore, await NonItemRowsAsync(connectionString));

        await MigrateToAsync(connectionString, "AddDigestItemSnapshots");

        Assert.Equal(9, await HistoryCountAsync(connectionString));
        Assert.Equal(SnapshotColumns, await SnapshotColumnsAsync(connectionString));
        Assert.Equal(["null null null null null null"], await SnapshotValuesAsync(connectionString));
        Assert.Equal(itemsBefore, await OriginalDigestItemRowsAsync(connectionString));
        Assert.Equal(othersBefore, await NonItemRowsAsync(connectionString));
    }

    private static readonly string[] SnapshotColumns =
        ["title text YES", "company text YES", "url text YES", "salary_ranges jsonb YES", "reason text YES", "gaps _text YES"];

    private static Task<List<string>> SnapshotColumnsAsync(string connectionString) => RowsAsync(
        connectionString,
        """
        SELECT column_name || ' ' || udt_name || ' ' || is_nullable FROM information_schema.columns
        WHERE table_schema = 'public' AND table_name = 'digest_items'
          AND column_name IN ('title', 'company', 'url', 'salary_ranges', 'reason', 'gaps')
        ORDER BY ordinal_position
        """);

    private static Task<List<string>> SnapshotValuesAsync(string connectionString) => RowsAsync(
        connectionString,
        """
        SELECT concat_ws(' ', coalesce(title, 'null'), coalesce(company, 'null'), coalesce(url, 'null'),
            coalesce(salary_ranges::text, 'null'), coalesce(reason, 'null'), coalesce(gaps::text, 'null'))
        FROM digest_items ORDER BY id
        """);

    /// <summary>The digest_items rows with only the columns they had before the snapshot, compared apart from the added ones.</summary>
    private static Task<List<string>> OriginalDigestItemRowsAsync(string connectionString) => RowsAsync(
        connectionString,
        "SELECT jsonb_build_object('id', id, 'digest_id', digest_id, 'offer_id', offer_id, 'position', position, 'score', score)::text FROM digest_items ORDER BY id");

    /// <summary>Every column of every row of every other application table.</summary>
    private static async Task<List<string>> NonItemRowsAsync(string connectionString)
    {
        var rows = await RowsAsync(
            connectionString,
            """
            SELECT 'raw ' || to_jsonb(r)::text FROM raw_offers r
            UNION ALL SELECT 'offer ' || to_jsonb(o)::text FROM offers o
            UNION ALL SELECT 'range ' || to_jsonb(s)::text FROM offer_salary_ranges s
            UNION ALL SELECT 'extraction ' || to_jsonb(e)::text FROM offer_extractions e
            UNION ALL SELECT 'embedding ' || to_jsonb(m)::text FROM offer_embeddings m
            UNION ALL SELECT 'score ' || to_jsonb(c)::text FROM offer_scores c
            UNION ALL SELECT 'digest ' || to_jsonb(d)::text FROM digests d
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            ORDER BY 1
            """);
        Assert.Equal(10, rows.Count);
        return rows;
    }

    private static async Task<List<string>> FeedbackRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT digest_item_id || ' ' || vote FROM digest_feedback ORDER BY digest_item_id", connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>Every column of every row of the six tables AddDigests must keep, offer_scores included.</summary>
    private static async Task<List<string>> SixTableRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'raw ' || to_jsonb(r)::text FROM raw_offers r
            UNION ALL SELECT 'offer ' || to_jsonb(o)::text FROM offers o
            UNION ALL SELECT 'range ' || to_jsonb(s)::text FROM offer_salary_ranges s
            UNION ALL SELECT 'extraction ' || to_jsonb(e)::text FROM offer_extractions e
            UNION ALL SELECT 'embedding ' || to_jsonb(m)::text FROM offer_embeddings m
            UNION ALL SELECT 'score ' || to_jsonb(c)::text FROM offer_scores c
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        Assert.Equal(6, rows.Count);
        return rows;
    }
}
