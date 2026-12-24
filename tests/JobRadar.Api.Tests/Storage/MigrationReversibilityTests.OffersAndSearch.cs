using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Pgvector;

namespace JobRadar.Api.Tests.Storage;

/// <summary>Offer extractions, embeddings, scores and the search indexes.</summary>
public sealed partial class MigrationReversibilityTests
{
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
    /// last-run column, the digest items' criteria marks, the raw offers' not-fully-read marker and the approvals' allowances (added by later expand-only migrations), so applying and reverting AddPgvectorStorage
    /// can be shown to keep the complete AddOfferSearchIndexes state.
    /// </summary>
    private static async Task<List<string>> EveryRowIncludingSearchColumnsAsync(string connectionString)
    {
        var rows = await RowsAsync(
            connectionString,
            """
            SELECT 'raw ' || (to_jsonb(r) - 'not_fully_read_since')::text FROM raw_offers r
            UNION ALL SELECT 'offer ' || to_jsonb(o)::text FROM offers o
            UNION ALL SELECT 'range ' || to_jsonb(s)::text FROM offer_salary_ranges s
            UNION ALL SELECT 'extraction ' || (to_jsonb(e) - 'empty_answer_retries')::text FROM offer_extractions e
            UNION ALL SELECT 'embedding ' || to_jsonb(m)::text FROM offer_embeddings m
            UNION ALL SELECT 'score ' || to_jsonb(c)::text FROM offer_scores c
            UNION ALL SELECT 'digest ' || to_jsonb(d)::text FROM digests d
            UNION ALL SELECT 'item ' || (to_jsonb(i) - 'criteria_marks')::text FROM digest_items i
            UNION ALL SELECT 'feedback ' || to_jsonb(f)::text FROM digest_feedback f
            UNION ALL SELECT 'approval ' || (to_jsonb(a) - 'application_helper_submits_per_month' - 'market_questions_per_month' - 'source_filter_calls_per_month')::text FROM cost_approvals a
            UNION ALL SELECT 'profile ' || to_jsonb(p)::text FROM owner_profile p
            UNION ALL SELECT 'cv ' || (to_jsonb(v) - 'upload_id')::text FROM owner_cv v
            UNION ALL SELECT 'scheduler ' || (to_jsonb(ps) - 'last_run_started_at')::text FROM pipeline_scheduler ps
            ORDER BY 1
            """);
        Assert.Equal(16, rows.Count);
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
            SELECT 'raw ' || (to_jsonb(r) - 'not_fully_read_since')::text FROM raw_offers r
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

    private static async Task MigrateToLatestAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        await context.Database.MigrateAsync();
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
            SELECT 'raw ' || (to_jsonb(r) - 'not_fully_read_since')::text FROM raw_offers r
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

    /// <summary>Every column of every row of the four tables AddOfferEmbeddings must keep, offer_extractions included.</summary>
    private static async Task<List<string>> PreservedRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'raw ' || (to_jsonb(r) - 'not_fully_read_since')::text FROM raw_offers r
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

    // ---- #271 AC11: AddRawOfferNotFullyRead adds and drops only raw_offers.not_fully_read_since ----

    private const string NotFullyReadColumn = "raw_offers.not_fully_read_since timestamptz YES ";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertingAddRawOfferNotFullyReadDropsOnlyItsColumnAndKeepsEveryRawOffer()
    {
        var connectionString = await postgres.CreateDatabaseMigratedToAsync("AddRawOfferNotFullyRead");
        Assert.Equal(24, await HistoryCountAsync(connectionString));
        await ExecuteAsync(connectionString, """
            INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash, not_fully_read_since) VALUES
            ('src-board', 'marked', '2027-01-03T06:00:00Z', '{"externalId":"marked","content":"Listing snippet"}', repeat('a', 64), '2027-01-03T06:00:00Z'),
            ('src-board', 'full', '2027-01-03T06:01:00Z', '{"externalId":"full","content":"Full page"}', repeat('b', 64), NULL);
            """);
        var schemaAfter = await SchemaColumnsAsync(connectionString);
        Assert.Contains(NotFullyReadColumn, schemaAfter);
        const string rawRows = "SELECT id || ' ' || source || ' ' || external_id || ' ' || fetched_at::text || ' ' || payload || ' ' || content_hash FROM raw_offers ORDER BY id";
        var rowsBefore = await RowsAsync(connectionString, rawRows);

        await MigrateToAsync(connectionString, "AddBoardReadPlan");

        Assert.Equal(23, await HistoryCountAsync(connectionString));
        var schemaReverted = await SchemaColumnsAsync(connectionString);
        Assert.Equal(schemaAfter.Where(c => c != NotFullyReadColumn).ToList(), schemaReverted);
        Assert.Equal(rowsBefore, await RowsAsync(connectionString, rawRows));

        await MigrateToAsync(connectionString, "AddRawOfferNotFullyRead");

        Assert.Equal(24, await HistoryCountAsync(connectionString));
        Assert.Equal(schemaAfter, await SchemaColumnsAsync(connectionString));
        Assert.Equal(rowsBefore, await RowsAsync(connectionString, rawRows));
        Assert.Equal(["null", "null"], await RowsAsync(connectionString, "SELECT coalesce(not_fully_read_since::text, 'null') FROM raw_offers ORDER BY id"));
    }
}
