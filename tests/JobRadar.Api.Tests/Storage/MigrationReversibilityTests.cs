using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Pgvector;

namespace JobRadar.Api.Tests.Storage;

public sealed class MigrationReversibilityTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly string[] LatestTables = ["cost_approvals", "cv_versions", "digest_feedback", "digest_items", "digests", "material_chunks", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offer_sources", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] OfferSourcesTables = ["cost_approvals", "cv_versions", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offer_sources", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] CvVersionsTables = ["cost_approvals", "cv_versions", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] OwnerMaterialTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_cv", "owner_material", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] PgvectorTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_cv", "owner_profile", "pipeline_scheduler", "profile_embeddings", "raw_offers"];
    private static readonly string[] SchedulerTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_cv", "owner_profile", "pipeline_scheduler", "raw_offers"];
    private static readonly string[] ProfileEmbeddingColumns = ["profile_version bpchar NO", "model text NO", "text_hash bpchar NO", "embedding vector NO", "embedded_at timestamptz NO"];
    private static readonly string[] OwnerCvTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_cv", "owner_profile", "raw_offers"];
    private static readonly string[] OwnerProfileTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "owner_profile", "raw_offers"];
    private static readonly string[] CostApprovalTables = ["cost_approvals", "digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "raw_offers"];
    private static readonly string[] FeedbackTables = ["digest_feedback", "digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "raw_offers"];
    private static readonly string[] DigestTables = ["digest_items", "digests", "offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "raw_offers"];
    private static readonly string[] ScoreTables = ["offer_embeddings", "offer_extractions", "offer_salary_ranges", "offer_scores", "offers", "raw_offers"];
    private static readonly string[] EmbeddingTables = ["offer_embeddings", "offer_extractions", "offer_salary_ranges", "offers", "raw_offers"];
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
            Assert.Equal(0, await context.OfferScores.CountAsync());
            Assert.Equal(0, await context.Digests.CountAsync());
            Assert.Equal(0, await context.DigestItems.CountAsync());
            Assert.Equal(0, await context.DigestFeedback.CountAsync());
            Assert.Equal(0, await context.OwnerProfiles.CountAsync());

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

        Assert.Equal(LatestTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(1L, await VectorExtensionCountAsync(connectionString));
        var schema = await SchemaColumnsAsync(connectionString);
        Assert.Contains(schema, line => line.StartsWith("offer_embeddings.vector _float4 NO", StringComparison.Ordinal));
        Assert.Contains(schema, line => line.StartsWith("offer_embeddings.embedding vector YES", StringComparison.Ordinal));
        Assert.Equal(
            ProfileEmbeddingColumns,
            schema.Where(line => line.StartsWith("profile_embeddings.", StringComparison.Ordinal))
                .Select(line => line["profile_embeddings.".Length..].TrimEnd()).ToList());
        // udt_name alone cannot tell dimensionless vector from vector(1536): check the declared types.
        Assert.Equal(["vector"], await RowsAsync(connectionString,
            "SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'profile_embeddings'::regclass AND attname = 'embedding'"));
        Assert.Equal([$"vector({OfferEmbedding.SearchDimensions})"], await RowsAsync(connectionString,
            "SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'offer_embeddings'::regclass AND attname = 'embedding'"));
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(CompiledMigrationCount, (await context.Database.GetAppliedMigrationsAsync()).Count());
            Assert.Equal(0, await context.OwnerProfiles.CountAsync());
            Assert.Equal(0, await context.OwnerCvs.CountAsync());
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
        // Scoped to its own target schema: the database starts at AddOfferEmbeddings, not at the latest migration.
        var connectionString = await postgres.CreateEmptyDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOfferEmbeddings");
        }

        Assert.Equal(EmbeddingTables, await OfferTablesPresentAsync(connectionString));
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
            await context.GetService<IMigrator>().MigrateAsync("AddOfferEmbeddings");
        }

        Assert.Equal(EmbeddingTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await PreservedRowsAsync(connectionString));
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            Assert.Equal(0, await context.OfferEmbeddings.CountAsync());
            Assert.Equal(3, (await context.Database.GetAppliedMigrationsAsync()).Count());
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddOfferScoresKeysScoresPerOfferAndProfileVersionAndCascadesOfferDeletes()
    {
        // Scoped to its own target schema: the database is at AddOfferScores, not at the latest migration.
        var connectionString = await postgres.CreateEmptyDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOfferScores");
        }

        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        await SeedScoreAsync(connectionString, 'c');
        await SeedScoreAsync(connectionString, 'd');

        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => SeedScoreAsync(connectionString, 'c'));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        Assert.Equal(2, await ScoreCountAsync(connectionString));

        await DeleteOfferAsync(connectionString);

        Assert.Equal(0, await ScoreCountAsync(connectionString));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOfferScoresDropsOnlyTheScoresAndReapplyingKeepsTheOtherFiveTables()
    {
        var connectionString = await postgres.CreateEmptyDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOfferEmbeddings");
        }

        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        var before = await FiveTableRowsAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOfferScores");
        }

        Assert.Equal(ScoreTables, await OfferTablesPresentAsync(connectionString));
        await SeedScoreAsync(connectionString, 'c');
        Assert.Equal(1, await ScoreCountAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOfferEmbeddings");
        }

        Assert.Equal(EmbeddingTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await FiveTableRowsAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOfferScores");
        }

        Assert.Equal(ScoreTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(before, await FiveTableRowsAsync(connectionString));
        Assert.Equal(0, await ScoreCountAsync(connectionString));
        Assert.Equal(4, await HistoryCountAsync(connectionString));
    }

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

    private static async Task SeedFeedbackAsync(string connectionString, long digestItemId, string vote)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) VALUES (@item, @vote, now());",
            connection);
        command.Parameters.AddWithValue("item", digestItemId);
        command.Parameters.AddWithValue("vote", vote);
        await command.ExecuteNonQueryAsync();
    }

    // ---- M1-T11 AC13: AddCostApprovals reverts and re-applies without touching the older tables -----------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddCostApprovalsDropsOnlyTheApprovalsAndReapplyingKeepsEveryOlderTablesRows()
    {
        // Scoped to its own target schema: the database is at AddCostApprovals, not at the latest migration.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddCostApprovals");
        Assert.Equal(CostApprovalTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(7, await HistoryCountAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO cost_approvals (environment, assumptions_hash, projected_monthly_usd, warning, breakdown, created_at, expires_at) "
            + "VALUES ('staging', repeat('a', 64), 12.5, false, '[]', now(), now() + interval '30 days');");
        var before = await EightTableRowsAsync(connectionString);
        var feedbackBefore = await FeedbackRowSnapshotAsync(connectionString);
        Assert.Single(feedbackBefore);
        Assert.Equal(1, await CostApprovalCountAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddDigestFeedback");
        }

        Assert.Equal(FeedbackTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(6, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await EightTableRowsAsync(connectionString));
        Assert.Equal(feedbackBefore, await FeedbackRowSnapshotAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddCostApprovals");
        }

        Assert.Equal(CostApprovalTables, await OfferTablesPresentAsync(connectionString));
        Assert.Equal(7, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await EightTableRowsAsync(connectionString));
        Assert.Equal(feedbackBefore, await FeedbackRowSnapshotAsync(connectionString));
        Assert.Equal(0, await CostApprovalCountAsync(connectionString));
    }

    // ---- M1-T5 AC1: AddOwnerProfile adds and drops only owner_profile -----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOwnerProfileDropsOnlyTheProfileAndReapplyingRecreatesItEmpty()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddCostApprovals");
        Assert.Equal(CostApprovalTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(7, await HistoryCountAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");
        await SeedCostApprovalAsync(connectionString);
        var before = await TenTableRowsAsync(connectionString);

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOwnerProfile");
        }

        Assert.Equal(OwnerProfileTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(8, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await TenTableRowsAsync(connectionString));
        Assert.Equal(
            ["id integer", "preferences character varying(8000)", "hard_filters jsonb", "version character(64)", "updated_at timestamp with time zone"],
            await OwnerProfileColumnsAsync(connectionString));
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (1, 'Small fictional teams.', repeat('e', 64), now());");
        Assert.Equal(["[]"], await OwnerProfileHardFiltersAsync(connectionString));

        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddCostApprovals");
        }

        Assert.Equal(CostApprovalTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(7, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await TenTableRowsAsync(connectionString));

        // Scoped to its own target schema: reapplying only AddOwnerProfile, as the later snapshot columns would change digest_items.
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            await context.GetService<IMigrator>().MigrateAsync("AddOwnerProfile");
        }

        Assert.Equal(OwnerProfileTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(8, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await TenTableRowsAsync(connectionString));
        Assert.Empty(await OwnerProfileHardFiltersAsync(connectionString));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondOwnerProfileRowIsRejectedByTheSingleRowCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (1, 'Small fictional teams.', repeat('e', 64), now());");

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (2, 'Another fictional row.', repeat('f', 64), now());"));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(["[]"], await OwnerProfileHardFiltersAsync(connectionString));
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

    // ---- #69 AC12: AddOwnerCv adds and drops only owner_cv ------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOwnerCvDropsOnlyTheCvAndReapplyingKeepsEveryOlderTablesRows()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddOwnerCv");
        Assert.Equal(OwnerCvTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(10, await HistoryCountAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");
        await SeedCostApprovalAsync(connectionString);
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (1, 'Small fictional teams.', repeat('e', 64), now());");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) "
            + "VALUES (1, '\\x255044462d', 'fictional.pdf', 'Fictional text.', 'Pdf', 5, repeat('f', 64), now());");
        Assert.Equal(1L, await OwnerCvCountAsync(connectionString));
        var before = await EveryTableButCvRowsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddDigestItemSnapshots");

        Assert.Equal(OwnerProfileTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(9, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await EveryTableButCvRowsAsync(connectionString));

        await MigrateToAsync(connectionString, "AddOwnerCv");

        Assert.Equal(OwnerCvTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(10, await HistoryCountAsync(connectionString));
        Assert.Equal(before, await EveryTableButCvRowsAsync(connectionString));
        Assert.Equal(0L, await OwnerCvCountAsync(connectionString));
    }

    // ---- #66 AC12: AddPipelineScheduler adds and drops only pipeline_scheduler -----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddPipelineSchedulerDropsOnlyItsTableAndReapplyingCreatesItWithTheSeedRow()
    {
        // Scoped to its own target schema: setup and reapply both target AddPipelineScheduler explicitly, so the
        // later search columns never enter the row comparison.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddPipelineScheduler");
        Assert.Equal(SchedulerTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(11, await HistoryCountAsync(connectionString));
        Assert.Equal(["1 False"], await SchedulerRowsAsync(connectionString));
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingAsync(connectionString);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");
        await SeedCostApprovalAsync(connectionString);
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (1, 'Small fictional teams.', repeat('e', 64), now());");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) "
            + "VALUES (1, '\\x255044462d', 'fictional.pdf', 'Fictional text.', 'Pdf', 5, repeat('f', 64), now());");
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true;");
        var rowsBefore = await EveryTableButCvRowsAsync(connectionString);
        var cvBefore = await RowsAsync(connectionString, "SELECT to_jsonb(c)::text FROM owner_cv c");
        var schemaBefore = (await SchemaColumnsAsync(connectionString)).Where(c => !c.StartsWith("pipeline_scheduler.", StringComparison.Ordinal)).ToList();

        await MigrateToAsync(connectionString, "AddOwnerCv");

        Assert.Equal(OwnerCvTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(10, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableButCvRowsAsync(connectionString));
        Assert.Equal(cvBefore, await RowsAsync(connectionString, "SELECT to_jsonb(c)::text FROM owner_cv c"));

        await MigrateToAsync(connectionString, "AddPipelineScheduler");

        Assert.Equal(SchedulerTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(11, await HistoryCountAsync(connectionString));
        Assert.Equal(["1 False"], await SchedulerRowsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableButCvRowsAsync(connectionString));
    }

    // ---- #115 AC1, AC3: AddPgvectorStorage adds and drops only profile_embeddings -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddPgvectorStorageDropsOnlyProfileEmbeddingsAndReapplyingRecreatesItEmpty()
    {
        // Scoped to its own target schema: the database starts at AddOfferSearchIndexes, so applying
        // AddPgvectorStorage alone must keep the complete existing state — every row with its search
        // columns, and the offer HNSW index and sync trigger #126 created — and reverting must restore it.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddOfferSearchIndexes");
        Assert.Equal(12, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        var reference = await postgres.CreateDatabaseMigratedToAsync("AddOfferSearchIndexes");
        var rowsBefore = await EveryRowIncludingSearchColumnsAsync(connectionString);
        var machineryBefore = await SearchMachineryAsync(connectionString);
        Assert.NotEmpty(machineryBefore);

        await MigrateToLatestAsync(connectionString);

        Assert.Equal(CompiledMigrationCount, await HistoryCountAsync(connectionString));
        Assert.Contains("profile_embeddings", await AllAppTablesAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowIncludingSearchColumnsAsync(connectionString));
        Assert.Equal(machineryBefore, await SearchMachineryAsync(connectionString));

        await SeedProfileEmbeddingAsync(connectionString);
        Assert.Single(await RowsAsync(connectionString, "SELECT to_jsonb(p)::text FROM profile_embeddings p"));

        await MigrateToAsync(connectionString, "AddOfferSearchIndexes");

        Assert.Equal(12, await HistoryCountAsync(connectionString));
        Assert.DoesNotContain("profile_embeddings", await AllAppTablesAsync(connectionString));
        Assert.Equal(await SchemaColumnsAsync(reference), await SchemaColumnsAsync(connectionString));
        Assert.Equal(1L, await VectorExtensionCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowIncludingSearchColumnsAsync(connectionString));
        Assert.Equal(machineryBefore, await SearchMachineryAsync(connectionString));

        await MigrateToLatestAsync(connectionString);

        Assert.Equal(CompiledMigrationCount, await HistoryCountAsync(connectionString));
        Assert.Empty(await RowsAsync(connectionString, "SELECT to_jsonb(p)::text FROM profile_embeddings p"));
        await AssertSearchColumnsFilledAsync(connectionString);
        Assert.Equal(rowsBefore, await EveryRowIncludingSearchColumnsAsync(connectionString));
        Assert.Equal(machineryBefore, await SearchMachineryAsync(connectionString));
    }

    /// <summary>
    /// Every column of every row of all thirteen tables, the search columns included and minus the scheduler's
    /// last-run column (added by a later expand-only migration), so applying and reverting AddPgvectorStorage
    /// can be shown to keep the complete AddOfferSearchIndexes state.
    /// </summary>
    private static async Task<List<string>> EveryRowIncludingSearchColumnsAsync(string connectionString)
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
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            UNION ALL SELECT 'cv ' || (to_jsonb(v) - 'upload_id')::text FROM owner_cv v
            UNION ALL SELECT 'scheduler ' || (to_jsonb(ps) - 'last_run_started_at')::text FROM pipeline_scheduler ps
            ORDER BY 1
            """);
        Assert.Equal(16, rows.Count);
        return rows;
    }

    // ---- #136 AC1, AC2: AddOwnerMaterial adds and drops only owner_material ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOwnerMaterialDropsOnlyItsTableAndReapplyingRecreatesItEmpty()
    {
        // Scoped to its own target schema: the predecessor (AddPipelineSchedulerLastRun) is seeded and snapshotted
        // before Up, so a change Up itself made to an existing table would show. The full scheduler and profile
        // embedding rows are compared too. AddPipelineSchedulerLastRun adds only a column, so the table set is
        // still PgvectorTables.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddPipelineSchedulerLastRun");
        Assert.Equal(PgvectorTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(14, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true;");
        var rowsBefore = await EveryTableRowSnapshotAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddOwnerMaterial");

        Assert.Equal(OwnerMaterialTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(15, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));
        var addedColumns = (await SchemaColumnsAsync(connectionString)).Except(schemaBefore).ToList();
        Assert.Equal(5, addedColumns.Count);
        Assert.All(addedColumns, column => Assert.StartsWith("owner_material.", column, StringComparison.Ordinal));
        Assert.Equal(schemaBefore, (await SchemaColumnsAsync(connectionString)).Where(c => !c.StartsWith("owner_material.", StringComparison.Ordinal)).ToList());
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Fictional project.', 'Fictional project body.', now());");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Note', 'Fictional note.', 'Fictional note body.', now());");
        Assert.Equal(2L, await OwnerMaterialCountAsync(connectionString));

        await MigrateToAsync(connectionString, "AddPipelineSchedulerLastRun");

        Assert.Equal(PgvectorTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(14, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));

        await MigrateToAsync(connectionString, "AddOwnerMaterial");

        Assert.Equal(OwnerMaterialTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(15, await HistoryCountAsync(connectionString));
        Assert.Equal(0L, await OwnerMaterialCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));
        Assert.Equal(schemaBefore, (await SchemaColumnsAsync(connectionString)).Where(c => !c.StartsWith("owner_material.", StringComparison.Ordinal)).ToList());
    }

    // ---- #163 AC8: AddOfferSources adds and drops only offer_sources ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOfferSourcesDropsOnlyItsTableAndReapplyingRecreatesItEmpty()
    {
        // Seed the predecessor before Up so the snapshot also exposes any changes made by Up itself.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddCvVersions");
        Assert.Equal(CvVersionsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(16, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true, last_run_started_at = now();");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Fictional project.', 'Fictional project body.', now());");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Note', 'Fictional note.', 'Fictional note body.', now());");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) "
            + "SELECT 1, upload_id, 'Generating', 'Fictional text.', now() FROM owner_cv;");
        var rowsBefore = await EveryTableRowSnapshotWithMaterialAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddOfferSources");

        Assert.Equal(OfferSourcesTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(17, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithMaterialAsync(connectionString));
        var addedColumns = (await SchemaColumnsAsync(connectionString)).Except(schemaBefore).ToList();
        Assert.Equal(13, addedColumns.Count);
        Assert.All(addedColumns, column => Assert.StartsWith("offer_sources.", column, StringComparison.Ordinal));
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at, last_run_at, last_status, offers_read, failure_reason) "
            + "VALUES ('Board', 'src-111111111111', 'Rss', 'https://example.test/feed', NULL, true, now(), now(), now(), 'Succeeded', 3, NULL);");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at) "
            + "VALUES ('Other board', 'src-222222222222', 'JustJoinIt', 'https://example.test/api', 'remote ok', false, now(), now());");
        Assert.Equal(2L, await OfferSourceCountAsync(connectionString));

        await MigrateToAsync(connectionString, "AddCvVersions");

        Assert.Equal(CvVersionsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(16, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithMaterialAsync(connectionString));

        await MigrateToAsync(connectionString, "AddOfferSources");

        Assert.Equal(OfferSourcesTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(17, await HistoryCountAsync(connectionString));
        Assert.Equal(0L, await OfferSourceCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithMaterialAsync(connectionString));
    }

    /// <summary>Every column of every row of the sixteen tables AddOfferSources must keep.</summary>
    private static async Task<List<string>> EveryTableRowSnapshotWithMaterialAsync(string connectionString)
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
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            UNION ALL SELECT 'cv ' || to_jsonb(v)::text FROM owner_cv v
            UNION ALL SELECT 'cv_version ' || to_jsonb(cv)::text FROM cv_versions cv
            UNION ALL SELECT 'material ' || to_jsonb(mat)::text FROM owner_material mat
            UNION ALL SELECT 'scheduler ' || to_jsonb(ps)::text FROM pipeline_scheduler ps
            UNION ALL SELECT 'profile_embedding ' || to_jsonb(pe)::text FROM profile_embeddings pe
            ORDER BY 1
            """);
        Assert.Equal(20, rows.Count);
        return rows;
    }

    private static async Task<long> OfferSourceCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM offer_sources", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    // ---- #137 AC3: AddMaterialChunks adds and drops only material_chunks ------------------------------------

    private static readonly string[] MaterialChunkColumns =
    [
        "id int8 NO", "source_kind varchar NO", "source_id int8 NO", "ordinal int4 NO", "text text NO",
        "text_hash bpchar NO", "model text NO", "embedding _float4 NO", "embedded_at timestamptz NO",
    ];

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddMaterialChunksDropsOnlyItsTableAndReapplyingRecreatesItEmpty()
    {
        // Seed the predecessor (AddOfferSources) before Up so the snapshot also exposes any change Up made itself.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddOfferSources");
        Assert.Equal(OfferSourcesTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(17, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true, last_run_started_at = now();");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Fictional project.', 'Fictional project body.', now()), "
            + "('Note', 'Fictional note.', 'Fictional note body.', now());");
        await ExecuteAsync(connectionString,
            "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) "
            + "SELECT 1, upload_id, 'Generating', 'Fictional text.', now() FROM owner_cv;");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offer_sources (display_name, archive_key, kind, url, filter, enabled, created_at, updated_at) "
            + "VALUES ('Board', 'src-333333333333', 'Rss', 'https://example.test/feed', NULL, true, now(), now());");
        var rowsBefore = await EveryTableRowSnapshotWithSourcesAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddMaterialChunks");

        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(CompiledMigrationCount, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithSourcesAsync(connectionString));
        var addedColumns = (await SchemaColumnsAsync(connectionString)).Except(schemaBefore).ToList();
        Assert.All(addedColumns, column => Assert.StartsWith("material_chunks.", column, StringComparison.Ordinal));
        Assert.Equal(schemaBefore, (await SchemaColumnsAsync(connectionString)).Where(c => !c.StartsWith("material_chunks.", StringComparison.Ordinal)).ToList());
        Assert.Equal(MaterialChunkColumns, await RowsAsync(connectionString,
            "SELECT column_name || ' ' || udt_name || ' ' || is_nullable FROM information_schema.columns "
            + "WHERE table_schema = 'public' AND table_name = 'material_chunks' ORDER BY ordinal_position"));
        await ExecuteAsync(
            connectionString,
            "INSERT INTO material_chunks (source_kind, source_id, ordinal, text, text_hash, model, embedding, embedded_at) "
            + $"VALUES ('Cv', 1, 0, 'Fictional CV chunk.', '{new string('a', 64)}', 'test/embedding-model', '{{0.5,0.25}}', now()), "
            + $"('Material', 1, 0, 'Fictional material chunk.', '{new string('b', 64)}', 'test/embedding-model', '{{0.125}}', now());");
        Assert.Equal(2L, await MaterialChunkCountAsync(connectionString));
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            "INSERT INTO material_chunks (source_kind, source_id, ordinal, text, text_hash, model, embedding, embedded_at) "
            + $"VALUES ('Cv', 1, 0, 'Another fictional chunk.', '{new string('c', 64)}', 'test/embedding-model', '{{1}}', now());"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

        await MigrateToAsync(connectionString, "AddOfferSources");

        Assert.Equal(OfferSourcesTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(17, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithSourcesAsync(connectionString));

        await MigrateToAsync(connectionString, "AddMaterialChunks");

        Assert.Equal(LatestTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(CompiledMigrationCount, await HistoryCountAsync(connectionString));
        Assert.Equal(0L, await MaterialChunkCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotWithSourcesAsync(connectionString));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AMaterialChunkRowWithAnotherSourceKindIsRejectedByTheCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            "INSERT INTO material_chunks (source_kind, source_id, ordinal, text, text_hash, model, embedding, embedded_at) "
            + $"VALUES ('Other', 1, 0, 'Fictional chunk.', '{new string('a', 64)}', 'test/embedding-model', '{{0.5}}', now());"));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(0L, await MaterialChunkCountAsync(connectionString));
    }

    /// <summary>Every column of every row of the seventeen tables AddMaterialChunks must keep.</summary>
    private static async Task<List<string>> EveryTableRowSnapshotWithSourcesAsync(string connectionString)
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
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            UNION ALL SELECT 'cv ' || to_jsonb(v)::text FROM owner_cv v
            UNION ALL SELECT 'cv_version ' || to_jsonb(cv)::text FROM cv_versions cv
            UNION ALL SELECT 'material ' || to_jsonb(mat)::text FROM owner_material mat
            UNION ALL SELECT 'source ' || to_jsonb(os)::text FROM offer_sources os
            UNION ALL SELECT 'scheduler ' || to_jsonb(ps)::text FROM pipeline_scheduler ps
            UNION ALL SELECT 'profile_embedding ' || to_jsonb(pe)::text FROM profile_embeddings pe
            ORDER BY 1
            """);
        Assert.Equal(21, rows.Count);
        return rows;
    }

    private static async Task<long> MaterialChunkCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM material_chunks", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOwnerMaterialRowWithAnotherKindIsRejectedByTheCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Other', 'Fictional title.', 'Fictional body.', now());"));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(0L, await OwnerMaterialCountAsync(connectionString));
    }

    // ---- #176 AC9: AddCvVersions adds owner_cv.upload_id and cv_versions, and drops only those -----------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddCvVersionsDropsOnlyCvVersionsAndTheUploadIdAndKeepsTheCvAndMaterial()
    {
        // Scoped to its own target schema: the predecessor (AddOwnerMaterial) is seeded and snapshotted before Up, so a
        // change Up made to an existing row or column would show.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddOwnerMaterial");
        Assert.Equal(OwnerMaterialTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(15, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_material (kind, title, body, updated_at) VALUES ('Project', 'Fictional project.', 'Fictional project body.', now()), "
            + "('Note', 'Fictional note.', 'Fictional note body.', now());");
        var rowsBefore = await EveryTableRowSnapshotAsync(connectionString);
        var materialBefore = await RowsAsync(connectionString, "SELECT to_jsonb(m)::text FROM owner_material m ORDER BY id");
        Assert.Equal(2, materialBefore.Count);
        var schemaBefore = await SchemaColumnsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddCvVersions");

        Assert.Equal(CvVersionsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(16, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));
        Assert.Equal(materialBefore, await RowsAsync(connectionString, "SELECT to_jsonb(m)::text FROM owner_material m ORDER BY id"));
        var firstUploadId = Assert.Single(await RowsAsync(connectionString, "SELECT upload_id::text FROM owner_cv WHERE upload_id IS NOT NULL"));
        Assert.Contains("owner_cv.upload_id uuid NO gen_random_uuid()", await SchemaColumnsAsync(connectionString));
        Assert.Equal(schemaBefore, (await SchemaColumnsAsync(connectionString))
            .Where(c => !c.StartsWith("cv_versions.", StringComparison.Ordinal) && !c.StartsWith("owner_cv.upload_id ", StringComparison.Ordinal)).ToList());
        Assert.Equal(
            ["CREATE UNIQUE INDEX \"PK_cv_versions\" ON public.cv_versions USING btree (offer_id, upload_id)"],
            await RowsAsync(connectionString, "SELECT indexdef FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'cv_versions' ORDER BY indexname"));
        Assert.Empty(await RowsAsync(connectionString, "SELECT to_jsonb(v)::text FROM cv_versions v"));
        await ExecuteAsync(connectionString, $"INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) VALUES (1, '{firstUploadId}', 'Generating', 'Fictional text.', now());");
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connectionString,
            $"INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) VALUES (1, '{firstUploadId}', 'Generating', 'Fictional text.', now());"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

        await MigrateToAsync(connectionString, "AddOwnerMaterial");

        Assert.Equal(OwnerMaterialTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(15, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));
        Assert.Equal(materialBefore, await RowsAsync(connectionString, "SELECT to_jsonb(m)::text FROM owner_material m ORDER BY id"));

        await MigrateToAsync(connectionString, "AddCvVersions");

        Assert.Equal(CvVersionsTables, await AllAppTablesAsync(connectionString));
        Assert.Equal(16, await HistoryCountAsync(connectionString));
        Assert.Empty(await RowsAsync(connectionString, "SELECT to_jsonb(v)::text FROM cv_versions v"));
        var secondUploadId = Assert.Single(await RowsAsync(connectionString, "SELECT upload_id::text FROM owner_cv WHERE upload_id IS NOT NULL"));
        Assert.NotEqual(firstUploadId, secondUploadId);
        Assert.Equal(rowsBefore, await EveryTableRowSnapshotAsync(connectionString));
        Assert.Equal(materialBefore, await RowsAsync(connectionString, "SELECT to_jsonb(m)::text FROM owner_material m ORDER BY id"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletingAnOfferDeletesItsCvVersions()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        await SeedAllFourTablesAsync(connectionString);
        await ExecuteAsync(connectionString, "INSERT INTO cv_versions (offer_id, upload_id, status, source_text, queued_at) VALUES (1, gen_random_uuid(), 'Generating', 'Fictional text.', now());");

        await DeleteOfferAsync(connectionString);

        Assert.Empty(await RowsAsync(connectionString, "SELECT to_jsonb(v)::text FROM cv_versions v"));
    }

    /// <summary>
    /// Every column of every row of the fourteen tables AddOwnerMaterial must keep, the full scheduler and profile
    /// embedding rows included; the CV without upload_id (added later by AddCvVersions), so it compares across both schemas.
    /// </summary>
    private static async Task<List<string>> EveryTableRowSnapshotAsync(string connectionString)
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
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            UNION ALL SELECT 'cv ' || (to_jsonb(v) - 'upload_id')::text FROM owner_cv v
            UNION ALL SELECT 'scheduler ' || to_jsonb(ps)::text FROM pipeline_scheduler ps
            UNION ALL SELECT 'profile_embedding ' || to_jsonb(pe)::text FROM profile_embeddings pe
            ORDER BY 1
            """);
        Assert.Equal(17, rows.Count);
        return rows;
    }

    /// <summary>The offer search machinery #126 created: the index definitions, the sync trigger and both functions.</summary>
    private static Task<List<string>> SearchMachineryAsync(string connectionString) => RowsAsync(
        connectionString,
        """
        SELECT 'index ' || indexname || ' ' || indexdef FROM pg_indexes
        WHERE schemaname = 'public' AND indexname IN ('IX_offer_embeddings_embedding', 'IX_offers_search_vector')
        UNION ALL SELECT 'trigger ' || pg_get_triggerdef(oid) FROM pg_trigger WHERE tgname = 'offer_embeddings_sync_vector'
        UNION ALL SELECT 'function ' || proname FROM pg_proc WHERE proname IN ('sync_offer_embedding_vector', 'offer_search_skills_text')
        ORDER BY 1
        """);

    private static async Task SeedProfileEmbeddingAsync(string connectionString)
    {
        // Dimensionless storage: a short vector is as valid as the pinned model's 1536 elements.
        float[] vector = [0.5f, 0.25f];
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO profile_embeddings (profile_version, model, text_hash, embedding, embedded_at) "
            + "VALUES (repeat('e', 64), 'fake/embed-a', repeat('b', 64), @vector::vector, now());",
            connection);
        command.Parameters.AddWithValue("vector", vector);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AProfileEmbeddingSavedThroughTheContextReadsBackWithItsVector()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        // Dimensionless storage: the entity and the column accept any dimension, not only the offer's 1536.
        float[] vector = [0.5f, 0.25f, 0.125f];
        var embeddedAt = new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            context.ProfileEmbeddings.Add(new ProfileEmbedding(new string('e', 64), "fake/embed-a", new string('b', 64), new Vector(vector), embeddedAt));
            await context.SaveChangesAsync();
        }

        await using (var fresh = PostgresContainerFixture.NewContext(connectionString))
        {
            var stored = await fresh.ProfileEmbeddings.AsNoTracking().SingleAsync();
            Assert.Equal(new string('e', 64), stored.ProfileVersion);
            Assert.Equal("fake/embed-a", stored.Model);
            Assert.Equal(new string('b', 64), stored.TextHash);
            Assert.Equal(vector, stored.Embedding.ToArray());
            Assert.Equal(embeddedAt, stored.EmbeddedAt);
        }
    }

    private static async Task<long> OwnerMaterialCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM owner_material", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    // ---- #126 AC1, AC8: AddOfferSearchIndexes adds and drops only the search columns -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddOfferSearchIndexesDropsOnlyTheSearchColumnsAndKeepsEveryRow()
    {
        // Scoped to its own target schema: the database starts at AddPipelineScheduler, not at the latest migration.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddPipelineScheduler");
        Assert.Equal(11, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        var schemaBefore = await SchemaColumnsAsync(connectionString);
        var rowsBefore = await OriginalColumnRowsAsync(connectionString);

        await MigrateToAsync(connectionString, "AddOfferSearchIndexes");

        Assert.Equal(12, await HistoryCountAsync(connectionString));
        await AssertSearchColumnsFilledAsync(connectionString);
        Assert.Equal(rowsBefore, await OriginalColumnRowsAsync(connectionString));

        await MigrateToAsync(connectionString, "AddPipelineScheduler");

        Assert.Equal(11, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await OriginalColumnRowsAsync(connectionString));
        Assert.Equal(1L, await VectorExtensionCountAsync(connectionString));
        Assert.Empty(await RowsAsync(connectionString,
            "SELECT indexname FROM pg_indexes WHERE schemaname = 'public' AND indexname IN ('IX_offer_embeddings_embedding', 'IX_offers_search_vector')"));
        Assert.Empty(await RowsAsync(connectionString,
            "SELECT tgname FROM pg_trigger WHERE tgname = 'offer_embeddings_sync_vector'"));
        Assert.Empty(await RowsAsync(connectionString,
            "SELECT proname FROM pg_proc WHERE proname IN ('sync_offer_embedding_vector', 'offer_search_skills_text')"));

        await MigrateToAsync(connectionString, "AddOfferSearchIndexes");

        Assert.Equal(12, await HistoryCountAsync(connectionString));
        await AssertSearchColumnsFilledAsync(connectionString);
        Assert.Equal(rowsBefore, await OriginalColumnRowsAsync(connectionString));
    }

    // ---- #126 AC9: a preinstalled vector extension survives Up and Down ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AddOfferSearchIndexesKeepsAPreinstalledVectorExtensionOnRevert()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddPipelineScheduler");
        await ExecuteAsync(connectionString, "CREATE EXTENSION vector;");
        var versionBefore = await RowsAsync(connectionString, "SELECT extversion FROM pg_extension WHERE extname = 'vector'");
        Assert.Single(versionBefore);
        await SeedAllFourTablesAsync(connectionString);
        await SeedEmbeddingOfLengthAsync(connectionString, offerId: 1, OfferEmbedding.SearchDimensions);

        await MigrateToLatestAsync(connectionString);

        Assert.Equal(["1 equal"], await EmbeddingMatchRowsAsync(connectionString));

        await MigrateToAsync(connectionString, "AddPipelineScheduler");

        Assert.Equal(versionBefore, await RowsAsync(connectionString, "SELECT extversion FROM pg_extension WHERE extname = 'vector'"));
    }

    // ---- #72: AddPipelineSchedulerLastRun adds and drops only last_run_started_at -----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddPipelineSchedulerLastRunDropsOnlyItsColumnAndKeepsEveryRow()
    {
        // Scoped to its own target schema: the database starts at AddPgvectorStorage, the migration before it.
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddPgvectorStorage");
        Assert.Equal(13, await HistoryCountAsync(connectionString));
        await SeedEveryTableWithSearchEmbeddingsAsync(connectionString);
        await SeedProfileEmbeddingAsync(connectionString);
        await ExecuteAsync(connectionString, "UPDATE pipeline_scheduler SET paused = true;");
        var schemaBefore = await SchemaColumnsAsync(connectionString);
        var rowsBefore = await EveryRowBeforeLastRunAsync(connectionString);

        await MigrateToAsync(connectionString, "AddPipelineSchedulerLastRun");

        Assert.Equal(14, await HistoryCountAsync(connectionString));
        Assert.Equal(["1 True"], await SchedulerRowsAsync(connectionString));
        // Expand-only: the new column starts null for the seeded row, and every earlier row is unchanged.
        Assert.Equal(["null"], await RowsAsync(connectionString,
            "SELECT COALESCE(last_run_started_at::text, 'null') FROM pipeline_scheduler WHERE id = 1"));
        Assert.Equal(rowsBefore, await EveryRowBeforeLastRunAsync(connectionString));

        await MigrateToAsync(connectionString, "AddPgvectorStorage");

        Assert.Equal(13, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaBefore, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowBeforeLastRunAsync(connectionString));

        await MigrateToAsync(connectionString, "AddPipelineSchedulerLastRun");

        Assert.Equal(14, await HistoryCountAsync(connectionString));
        Assert.Equal(rowsBefore, await EveryRowBeforeLastRunAsync(connectionString));
    }

    // ---- #126 AC10: the model matches the migrations --------------------------------------------------------

    [Fact]
    public void TheModelHasNoPendingChangesAgainstTheMigrations()
    {
        using var context = PostgresContainerFixture.NewContext("Host=localhost;Database=unused");
        Assert.False(context.Database.HasPendingModelChanges());
    }

    /// <summary>AC1: the extension, the vector(1536) column, the backfill and the generated search vectors.</summary>
    private static async Task AssertSearchColumnsFilledAsync(string connectionString)
    {
        Assert.Equal(1L, await VectorExtensionCountAsync(connectionString));
        Assert.Equal([$"vector({OfferEmbedding.SearchDimensions})"], await RowsAsync(connectionString,
            "SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'offer_embeddings'::regclass AND attname = 'embedding'"));
        Assert.Equal(["1 equal", "2 null"], await EmbeddingMatchRowsAsync(connectionString));
        Assert.Equal(0L, await SearchVectorNullCountAsync(connectionString));
    }

    /// <summary>Per embedding row: equal to the real[] cast for 1536-element vectors, NULL for any other length.</summary>
    private static Task<List<string>> EmbeddingMatchRowsAsync(string connectionString) => RowsAsync(
        connectionString,
        """
        SELECT offer_id || ' ' ||
            CASE WHEN cardinality(vector) = 1536
                THEN CASE WHEN embedding = vector::vector THEN 'equal' ELSE 'different' END
                ELSE CASE WHEN embedding IS NULL THEN 'null' ELSE 'not-null' END
            END
        FROM offer_embeddings ORDER BY offer_id
        """);

    private static async Task<long> SearchVectorNullCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM offers WHERE search_vector IS NULL", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    private static async Task<long> VectorExtensionCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_extension WHERE extname = 'vector'", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    /// <summary>
    /// Every column of every row of all thirteen tables, minus the two search columns and the scheduler's
    /// last-run column (each added by a later expand-only migration), so the same snapshot compares the schema
    /// before Up, after Down and after Up again.
    /// </summary>
    private static async Task<List<string>> OriginalColumnRowsAsync(string connectionString)
    {
        var rows = await RowsAsync(
            connectionString,
            """
            SELECT 'raw ' || to_jsonb(r)::text FROM raw_offers r
            UNION ALL SELECT 'offer ' || (to_jsonb(o) - 'search_vector')::text FROM offers o
            UNION ALL SELECT 'range ' || to_jsonb(s)::text FROM offer_salary_ranges s
            UNION ALL SELECT 'extraction ' || to_jsonb(e)::text FROM offer_extractions e
            UNION ALL SELECT 'embedding ' || (to_jsonb(m) - 'embedding')::text FROM offer_embeddings m
            UNION ALL SELECT 'score ' || to_jsonb(c)::text FROM offer_scores c
            UNION ALL SELECT 'digest ' || to_jsonb(d)::text FROM digests d
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            UNION ALL SELECT 'cv ' || (to_jsonb(v) - 'upload_id')::text FROM owner_cv v
            UNION ALL SELECT 'scheduler ' || (to_jsonb(ps) - 'last_run_started_at')::text FROM pipeline_scheduler ps
            ORDER BY 1
            """);
        Assert.Equal(16, rows.Count);
        return rows;
    }

    /// <summary>
    /// Every column of every row of all fourteen tables at AddPgvectorStorage, the profile embedding included,
    /// minus the scheduler's last-run column, so the same snapshot compares the state before Up, after Down
    /// and after Up again.
    /// </summary>
    private static async Task<List<string>> EveryRowBeforeLastRunAsync(string connectionString)
    {
        var rows = await RowsAsync(
            connectionString,
            """
            SELECT 'raw ' || to_jsonb(r)::text FROM raw_offers r
            UNION ALL SELECT 'offer ' || (to_jsonb(o) - 'search_vector')::text FROM offers o
            UNION ALL SELECT 'range ' || to_jsonb(s)::text FROM offer_salary_ranges s
            UNION ALL SELECT 'extraction ' || to_jsonb(e)::text FROM offer_extractions e
            UNION ALL SELECT 'embedding ' || (to_jsonb(m) - 'embedding')::text FROM offer_embeddings m
            UNION ALL SELECT 'score ' || to_jsonb(c)::text FROM offer_scores c
            UNION ALL SELECT 'digest ' || to_jsonb(d)::text FROM digests d
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            UNION ALL SELECT 'cv ' || (to_jsonb(v) - 'upload_id')::text FROM owner_cv v
            UNION ALL SELECT 'scheduler ' || (to_jsonb(ps) - 'last_run_started_at')::text FROM pipeline_scheduler ps
            UNION ALL SELECT 'profile_embedding ' || to_jsonb(pe)::text FROM profile_embeddings pe
            ORDER BY 1
            """);
        Assert.Equal(17, rows.Count);
        return rows;
    }

    /// <summary>Every table the revert must keep, with a 1536-element and a 16-element embedding.</summary>
    private static async Task SeedEveryTableWithSearchEmbeddingsAsync(string connectionString)
    {
        await SeedAllFourTablesAsync(connectionString);
        await ExecuteAsync(
            connectionString,
            "INSERT INTO raw_offers (id, source, external_id, fetched_at, payload, content_hash) "
            + "VALUES (2, 'fixture', 'x-2', now(), 'Made-up offer https://example.test/2', repeat('a', 64));");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO offers (id, raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills) "
            + "VALUES (2, 2, 'Designer', 'https://example.test/2', '{B2B}', '{}', '{Figma}', '{}');");
        await SeedEmbeddingOfLengthAsync(connectionString, offerId: 1, OfferEmbedding.SearchDimensions);
        await SeedEmbeddingOfLengthAsync(connectionString, offerId: 2, 16);
        await SeedScoreAsync(connectionString, 'c');
        await SeedDigestAsync(connectionString, digestId: 1, position: 1);
        await SeedFeedbackAsync(connectionString, digestItemId: 1, vote: "Up");
        await SeedCostApprovalAsync(connectionString);
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (1, 'Small fictional teams.', repeat('e', 64), now());");
        await ExecuteAsync(
            connectionString,
            "INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) "
            + "VALUES (1, '\\x255044462d', 'fictional.pdf', 'Fictional text.', 'Pdf', 5, repeat('f', 64), now());");
    }

    private static async Task SeedEmbeddingOfLengthAsync(string connectionString, long offerId, int length)
    {
        var vector = Enumerable.Range(0, length).Select(i => i == 0 ? 0.5f : 0.25f).ToArray();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO offer_embeddings (offer_id, model, text_hash, vector, embedded_at) VALUES (@id, 'fake/embed-a', repeat('b', 64), @vector, now());",
            connection);
        command.Parameters.AddWithValue("id", offerId);
        command.Parameters.AddWithValue("vector", vector);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task MigrateToLatestAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        await context.Database.MigrateAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondPipelineSchedulerRowIsRejectedByTheSingleRowCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteAsync(connectionString, "INSERT INTO pipeline_scheduler (id, paused, updated_at) VALUES (2, false, now());"));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    private static async Task<List<string>> SchedulerRowsAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        // Projected, not the whole entity: this reads schemas from before last_run_started_at existed too.
        return (await context.PipelineSchedulers.AsNoTracking().OrderBy(s => s.Id).Select(s => new { s.Id, s.Paused }).ToListAsync())
            .Select(s => $"{s.Id} {s.Paused}")
            .ToList();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASecondOwnerCvRowIsRejectedByTheSingleRowCheck()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        const string Insert = "INSERT INTO owner_cv (id, content, file_name, extracted_text, content_type, size_bytes, sha256, uploaded_at) "
            + "VALUES ({0}, '\\x255044462d', 'fictional.pdf', 'Fictional text.', 'Pdf', 5, repeat('f', 64), now());";
        await ExecuteAsync(connectionString, string.Format(System.Globalization.CultureInfo.InvariantCulture, Insert, 1));

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteAsync(connectionString, string.Format(System.Globalization.CultureInfo.InvariantCulture, Insert, 2)));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(1L, await OwnerCvCountAsync(connectionString));
    }

    private static async Task<long> OwnerCvCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM owner_cv", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    /// <summary>Every column of every row of the eleven tables AddOwnerCv must keep, digest_items and owner_profile included.</summary>
    private static async Task<List<string>> EveryTableButCvRowsAsync(string connectionString)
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
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            ORDER BY 1
            """);
        Assert.Equal(11, rows.Count);
        return rows;
    }

    private static readonly string[] SnapshotColumns =
        ["title text YES", "company text YES", "url text YES", "salary_ranges jsonb YES", "reason text YES", "gaps _text YES"];

    /// <summary>The number of migrations this build contains, so the history counts follow new migrations.</summary>
    private static int CompiledMigrationCount
    {
        get
        {
            using var context = PostgresContainerFixture.NewContext("Host=localhost;Database=unused");
            return context.Database.GetMigrations().Count();
        }
    }

    private static async Task MigrateToAsync(string connectionString, string target)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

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

    /// <summary>Every column of the public schema, by table, so Down can be shown to restore it exactly.</summary>
    private static Task<List<string>> SchemaColumnsAsync(string connectionString) => RowsAsync(
        connectionString,
        """
        SELECT table_name || '.' || column_name || ' ' || udt_name || ' ' || is_nullable || ' ' || coalesce(column_default, '')
        FROM information_schema.columns WHERE table_schema = 'public' ORDER BY table_name, ordinal_position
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

    private static async Task<List<string>> RowsAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { new NpgsqlBatchCommand(sql) } };
        var rows = new List<string>();
        await using var reader = await batch.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static Task SeedCostApprovalAsync(string connectionString) => ExecuteAsync(
        connectionString,
        "INSERT INTO cost_approvals (environment, assumptions_hash, projected_monthly_usd, warning, breakdown, created_at, expires_at) "
        + "VALUES ('staging', repeat('a', 64), 12.5, false, '[]', now(), now() + interval '30 days');");

    /// <summary>Every column of every row of the ten tables AddOwnerProfile must keep.</summary>
    private static async Task<List<string>> TenTableRowsAsync(string connectionString)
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
            UNION ALL SELECT 'digest ' || to_jsonb(d)::text FROM digests d
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || to_jsonb(a)::text FROM cost_approvals a
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        Assert.Equal(10, rows.Count);
        return rows;
    }

    private static async Task<List<string>> OwnerProfileColumnsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT column_name || ' ' || data_type || coalesce('(' || character_maximum_length || ')', '') FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'owner_profile' ORDER BY ordinal_position",
            connection);
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private static async Task<List<string>> OwnerProfileHardFiltersAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT hard_filters::text FROM owner_profile ORDER BY id", connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>Every table in the public schema except EF's migration history, so an unexpected extra table shows.</summary>
    private static async Task<List<string>> AllAppTablesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_name <> '__EFMigrationsHistory' ORDER BY table_name",
            connection);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task<long> CostApprovalCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM cost_approvals", connection);
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    /// <summary>Every column of every digest_feedback row (item, vote and recorded_at), so any rewrite shows.</summary>
    private static async Task<List<string>> FeedbackRowSnapshotAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT to_jsonb(f)::text FROM digest_feedback f ORDER BY digest_item_id", connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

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

    /// <summary>Every column of every row of the eight tables AddDigestFeedback must keep, the digest tables included.</summary>
    private static async Task<List<string>> EightTableRowsAsync(string connectionString)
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
            UNION ALL SELECT 'digest ' || to_jsonb(d)::text FROM digests d
            UNION ALL SELECT 'item ' || to_jsonb(i)::text FROM digest_items i
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        Assert.Equal(8, rows.Count);
        return rows;
    }

    private static async Task SeedDigestAsync(string connectionString, long digestId, int position)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO digests (id, composed_at, profile_version, offer_count) VALUES (@id, now(), repeat('c', 64), 1);",
            connection);
        command.Parameters.AddWithValue("id", digestId);
        await command.ExecuteNonQueryAsync();
        await SeedDigestItemAsync(connectionString, digestId, position);
    }

    private static async Task SeedDigestItemAsync(string connectionString, long digestId, int position)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO digest_items (digest_id, offer_id, position, score) VALUES (@digest, 1, @position, 70);",
            connection);
        command.Parameters.AddWithValue("digest", digestId);
        command.Parameters.AddWithValue("position", position);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { new NpgsqlBatchCommand(sql) } };
        await batch.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(string connectionString, string table)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = table switch
        {
            "offers" => new NpgsqlCommand("SELECT count(*) FROM offers", connection),
            "digests" => new NpgsqlCommand("SELECT count(*) FROM digests", connection),
            "digest_items" => new NpgsqlCommand("SELECT count(*) FROM digest_items", connection),
            _ => throw new ArgumentOutOfRangeException(nameof(table)),
        };
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<int> HistoryCountAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return (await context.Database.GetAppliedMigrationsAsync()).Count();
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

    private static async Task SeedScoreAsync(string connectionString, char profileVersionDigit)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO offer_scores (offer_id, profile_version, content_hash, status, score, reason, gaps, attempts, cost_usd, scored_at)
                VALUES (1, repeat(@digit, 64), repeat('a', 64), 'Succeeded', 70, 'Fits.', '{Python}', 1, 0.001, now());
            """,
            connection);
        command.Parameters.AddWithValue("digit", profileVersionDigit.ToString());
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DeleteOfferAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("DELETE FROM offer_embeddings; DELETE FROM offers WHERE id = 1;", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScoreCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM offer_scores", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Every column of every row of the five tables AddOfferScores must keep, offer_embeddings included.</summary>
    private static async Task<List<string>> FiveTableRowsAsync(string connectionString)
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
            ORDER BY 1
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        Assert.Equal(5, rows.Count);
        return rows;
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
        command.Parameters.AddWithValue("names", LatestTables);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }
}
